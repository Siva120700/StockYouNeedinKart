s = open('smc.py').read(); exec(s[:s.index('SETUPS = [')])
import itertools, warnings; warnings.filterwarnings('ignore')
o, h, l, c = [x.values for x in (O, H, L, C)]; N, J = c.shape
um = ((H-C.shift())/C.shift()).clip(lower=0); dm = ((C.shift()-L)/C.shift()).clip(lower=0)
MV = {1: np.mean([sm(um, k).values for k in (3, 4, 5)], axis=0), -1: np.mean([sm(dm, k).values for k in (3, 4, 5)], axis=0)}
HM = ['09:15', '10:15', '11:15', '12:15', '13:15', '14:15', '15:15']
hd = pd.read_csv('h2.csv'); hd['d'] = hd.t.str[:10]; hd['hm'] = hd.t.str[11:16]
hd = hd[hd.symbol.isin(cs) & (hd.symbol != 'ITC') & hd.hm.isin(HM)]
DI = {d: i for i, d in enumerate(dates)}; CJ = {x: j for j, x in enumerate(cs)}
hd = hd[hd.d.isin(DI)]; a_, b_, k_ = hd.d.map(DI).values, hd.symbol.map(CJ).values, hd.hm.map({x: i for i, x in enumerate(HM)}).values
A = {}
for nm in ('open', 'high', 'low', 'close', 'volume'):
    A[nm] = np.full((N, 7, J), np.nan); A[nm][a_, k_, b_] = hd[nm].values
ho, hh, hl, hc, hv = [A[x] for x in ('open', 'high', 'low', 'close', 'volume')]
# drop stock-days where hourly and daily candles disagree on yesterday's close or today's range
pc = np.full_like(c, np.nan); pc[1:] = c[:-1]
with np.errstate(all='ignore'):
    ok = (abs(np.nanmax(hh, 1)/h-1) < .003) & (abs(np.nanmin(hl, 1)/l-1) < .003)
START = int(np.searchsorted(dates, '2023-11-27'))
# --- live measures at the close of hour k (only bars 0..k of today, plus history)
prevc = np.concatenate([pc[:, None, :], hc[:, :-1, :]], axis=1)
val = hc*hv; flow = (hc/prevc-1)*val
F = np.nancumsum(flow, 1); W = np.nancumsum(val, 1)
base = pd.DataFrame(hv.reshape(N, -1)).rolling(20, min_periods=15).mean().shift().values.reshape(N, 7, J)
rv = hv/base; loc = (hc-hl)/(hh-hl)
secs = sorted(x for x in set(lab) if (lab == x).sum() >= 3); SI = np.array([secs.index(x) if x in secs else -1 for x in lab.values])
SF = np.stack([np.nansum(F[:, :, SI == q], 2)/np.nansum(W[:, :, SI == q], 2) for q in range(len(secs))], 2)
rank = np.argsort(np.argsort(-SF, axis=2), axis=2)
LV = np.zeros((N, 7, J), int)
for j in range(J):
    if SI[j] >= 0: LV[:, :, j] = np.where(rank[:, :, SI[j]] < 2, 1, np.where(rank[:, :, SI[j]] >= len(secs)-2, -1, 0))
DY = np.zeros((N, J), int); DY[1:] = G[:-1]      # yesterday's close ranking
SIG = {}
for D in (1, -1):
    lev = np.full_like(c, np.nan); X = np.zeros((N, J), bool)
    lev[2:] = np.maximum(h[1:-1], h[:-2]) if D > 0 else np.minimum(l[1:-1], l[:-2])   # level for day i, from i-1 and i-2
    X[2:] = (h[2:] > lev[2:]) if D > 0 else (l[2:] < lev[2:])
    prevcross = np.zeros((N, J), bool); prevcross[1:] = X[:-1]
    mv = np.full_like(c, np.nan); mv[1:] = MV[D][:-1]
    ext = np.full_like(c, np.nan); ext[2:] = np.minimum(l[1:-1], l[:-2]) if D > 0 else np.maximum(h[1:-1], h[:-2])
    bd_lo, bd_hi = np.minimum(o, c), np.maximum(o, c)
    body = np.full_like(c, np.nan); body[2:] = np.minimum(bd_lo[1:-1], bd_lo[:-2]) if D > 0 else np.maximum(bd_hi[1:-1], bd_hi[:-2])
    beyond = (hc-lev[:, None, :])*D > 0
    seen = np.cumsum(beyond, 1); first = beyond & (seen == 1)       # first hourly close beyond the level today
    first[:, 5:, :] = False; first &= ok[:, None, :] & ~prevcross[:, None, :]; first[:START] = False
    fl_ok = (F*D > 0) & (rv >= 1.5) & ((loc >= .6) if D > 0 else (loc <= .4))
    SIG[D] = (lev, mv, body, first, fl_ok)
print('stocks', J-1, 'sectors', len(secs), 'usable stock-days', int(ok[START:].sum()), 'share', round(float(ok[START:].mean()), 3))
for D in (1, -1): print('fresh hourly-close crosses', D, int(SIG[D][3].sum()))

def walk(i, k, j, D, e, S, T, hold):
    """From the open of hour k on day i. Stop first inside an hour. hold=0: exit at today's 15:15 open."""
    for d in range(i, min(N, i+max(hold, 1))):
        for q in range(k if d == i else 0, 7):
            op = ho[d, q, j]
            if not op > 0: continue
            if d == i and q == k: pass
            elif (op-S)*D <= 0: return op, d, 'stop'
            elif (op-T)*D >= 0: return op, d, 'target'
            if hold == 0 and q == 6: return op, d, 'close'
            a, f = (hl[d, q, j], hh[d, q, j]) if D > 0 else (hh[d, q, j], hl[d, q, j])
            if (a-S)*D <= 0: return S, d, 'stop'
            if (f-T)*D >= 0: return T, d, 'target'
            last = hc[d, q, j]
    if d < i+max(hold, 1)-1: return None
    return last, d, 'time'

def pick(D, sect, flow_on):
    lev, mv, body, first, fl_ok = SIG[D]; m_ = first.copy()
    if sect == 'daily': m_ &= DY[:, None, :] == D
    if sect == 'live': m_ &= LV == D
    if sect == 'both': m_ &= (DY[:, None, :] == D) & (LV == D)
    if sect == 'live-opposite': m_ &= LV == -D
    if flow_on: m_ &= fl_ok
    return np.argwhere(m_)

def sim(D, sect, flow_on, pct, hold, rr=1.5):
    lev, mv, body, first, fl_ok = SIG[D]; out = []; busy = {}
    for i, k, j in pick(D, sect, flow_on):
        if busy.get(j, -1) >= i: continue
        e = ho[i, k+1, j]
        if not e > 0 or not body[i, j] > 0 or not mv[i, j] > 0: continue
        two = e*(1-D*pct); S = max(two, body[i, j]) if D > 0 else min(two, body[i, j]); T = lev[i, j]*(1+D*mv[i, j]); R = (e-S)*D
        if R < e*.002 or (T-e)*D < rr*R: continue
        w = walk(i, k+1, j, D, e, S, T, hold)
        if w is None: continue
        x, d, why = w; g = D*(x/e-1); busy[j] = d
        out.append((i, k+1, j, g, g-COST-(CARRY*(d-i) if D > 0 else 0), d-i, why, R/e, abs(T/e-1), e, S, T))
    return pd.DataFrame(out, columns='i k j g net b why risk tgt e S T'.split())

def control(q, D, hold, seed=1):
    rng = np.random.default_rng(seed); out = []
    for r in q.itertuples():
        pool = np.where((ho[r.i, r.k] > 0) & ok[r.i])[0]
        for j in rng.choice(pool, 3):
            e = ho[r.i, r.k, j]; w = walk(r.i, r.k, j, D, e, e*(1-D*r.risk), e*(1+D*r.tgt), hold)
            if w: out.append((r.i, D*(w[0]/e-1)-COST-(CARRY*(w[1]-r.i) if D > 0 else 0)))
    P = pd.DataFrame(out, columns=['i', 'net'])
    return [100*P[f].net.mean() for f in (P.i < sp, P.i >= sp)]
def stat(q):
    if len(q) < 15: return f'n {len(q):5}'
    p = q.net; gg = (p-p.mean()).groupby(q.i//5).sum(); t = p.mean()/(np.sqrt((gg**2).sum())/len(p))
    return f'n {len(q):5} win {100*(p>0).mean():3.0f}% gross {100*q.g.mean():6.3f} net {100*p.mean():6.2f} t {t:5.1f} PF {p[p>0].sum()/-p[p<=0].sum():4.2f} stop {100*q.risk.median():.1f}% tgt {100*q.tgt.median():.1f}% worst {100*p.min():.0f}%'

HALF = int(np.searchsorted(dates, '2025-05-27')); Y = [int(np.searchsorted(dates, d)) for d in ('2023-11-27','2024-11-27','2025-11-27')]+[N]
SR = np.full((N,7,J), np.nan); RT = hc/pc[:,None,:]-1
for q in range(len(secs)): SR[:,:,SI==q] = np.nanmean(RT[:,:,SI==q],2)[:,:,None]
SFJ = np.full((N,7,J), np.nan)
for q in range(len(secs)): SFJ[:,:,SI==q] = SF[:,:,q][:,:,None]
raw = pd.read_csv('d.csv'); ix = raw[raw.kind=='sector_index'].pivot(index='d',columns='symbol',values='close').reindex(dates).ffill()
tr = (ix > ix.rolling(20).mean()).astype(float).where(ix.rolling(20).mean().notna()); TRD = np.full((N,J), np.nan)
for j in range(J):
    if lab.iloc[j] in tr.columns: TRD[1:,j] = np.where(tr[lab.iloc[j]].values[:-1] > 0, 1, np.where(tr[lab.iloc[j]].values[:-1] == 0, -1, np.nan))
print('sector indices with data', sorted(set(lab)&set(tr.columns)), 'without', sorted(set(lab)-set(tr.columns)))
_p = pick
def pick(D, sect, fo):
    a = _p(D, 'all', fo)
    if sect == 'all': return a
    i_,k_,j_ = a.T
    if sect == 'live flow': m_ = SFJ[i_,k_,j_]*D > 0
    if sect == 'live return': m_ = SR[i_,k_,j_]*D > 0
    if sect == 'index trend': m_ = TRD[i_,j_] == D
    if sect == 'all three': m_ = (SFJ[i_,k_,j_]*D > 0)&(SR[i_,k_,j_]*D > 0)&(TRD[i_,j_] == D)
    if sect == 'against': m_ = (SFJ[i_,k_,j_]*D < 0)&(SR[i_,k_,j_]*D < 0)
    return a[m_]
def line(q):
    if len(q) < 15: return f'n {len(q):5}'
    p=q.net; w=[x.values for _,x in p.groupby(q.i//5)]; rng=np.random.default_rng(0)
    bs=[np.concatenate([w[a] for a in rng.integers(len(w),size=len(w))]).mean()*100 for _ in range(1000)]
    yr=' '.join(f'{100*x.net.mean():+.2f}({len(x)})' if len(x) else '-' for x in (q[(q.i>=a)&(q.i<b)] for a,b in zip(Y,Y[1:])))
    return f'n {len(q):5} win {100*(p>0).mean():3.0f}% gross {100*q.g.mean():6.3f} net {100*p.mean():6.3f} CI [{np.percentile(bs,2.5):+.2f},{np.percentile(bs,97.5):+.2f}] PF {p[p>0].sum()/-p[p<=0].sum():4.2f} worst {100*p.min():.0f}% | years {yr}'
def ctrl(q,D,hold):
    rng=np.random.default_rng(1); out=[]
    for r in q.itertuples():
        pool=np.where((ho[r.i,r.k]>0)&ok[r.i])[0]
        for j in rng.choice(pool,3):
            e=ho[r.i,r.k,j]; w=walk(r.i,r.k,j,D,e,e*(1-D*r.risk),e*(1+D*r.tgt),hold)
            if w: out.append(D*(w[0]/e-1)-COST-(CARRY*(w[1]-r.i) if D>0 else 0))
    return 100*np.mean(out)
keep=[]; tot=0; good=[]; NL=chr(10)
for D,hold,pct in itertools.product((1,-1),(0,5),(.01,.02)):
    nm=f'{"BUY" if D>0 else "SELL"} {"same-day" if hold==0 else "5-day"} {pct:.0%}'
    print(NL+'===',nm)
    for sect,fo in itertools.product(('all','live flow','live return','index trend','all three','against'),(False,True)):
        q=sim(D,sect,fo,pct,hold); extra=''
        if sect in('all','all three') and len(q)>=15: extra=f' | random {ctrl(q,D,hold):.3f}'
        print(f'{sect+(" +flow" if fo else ""):18}',line(q)+extra,flush=True)
        tot+=1
        if len(q)>=50:
            ys=[q[(q.i>=a)&(q.i<b)].net.mean() for a,b in zip(Y,Y[1:])]
            if all(v>0 for v in ys): good.append((nm,sect,fo,len(q),round(100*q.net.mean(),3)))
        keep.append(q.assign(side='BUY' if D>0 else 'SELL',max_days=hold,max_stop=pct,sector_check=sect,flow=fo))
print(NL+'variants',tot,'positive in all three years (n>=50):',len(good)); [print('  ',g) for g in good]
K=pd.concat(keep); K['sector']=[lab.iloc[j] for j in K.j]; K['symbol']=[cs[j] for j in K.j]; K['date']=[dates[i] for i in K.i]; K['time']=[HM[k] for k in K.k]
for hold,fo in ((5,True),(5,False),(0,True)):
    B=K[(K.sector_check=='all')&(K.max_stop==.01)&(K.max_days==hold)&(K.flow==fo)]
    print(NL+'SECTORS, 1% stop, hold',hold,'flow',fo)
    for sd,g in B.groupby('side'):
        t=g.groupby('sector').agg(n=('net','size'),net=('net',lambda v:100*v.mean()),win=('net',lambda v:100*(v>0).mean()))
        a=g[g.i<HALF].groupby('sector').net; b=g[g.i>=HALF].groupby('sector').net
        t['n1']=a.size();t['h1']=100*a.mean();t['n2']=b.size();t['h2']=100*b.mean(); print(sd); print(t.sort_values('net',ascending=False).round(2).to_string())
        u=t.dropna(); win_=u[u.h1>0].index; g2=g[g.i>=HALF]
        print(f'   half1 vs half2 rank corr {u.h1.rank().corr(u.h2.rank()):.2f}; sectors positive in half 1: {len(win_)} -> half 2 net {100*g2[g2.sector.isin(win_)].net.mean():.2f} (others {100*g2[~g2.sector.isin(win_)].net.mean():.2f})')
# how many independent days, and a one-trade-at-a-time view in R
B=K[(K.sector_check=='all')&(K.max_stop==.01)&(K.max_days==5)&K.flow]
print(NL+'all sectors +flow 5d 1%: trades',len(B),'days',B.i.nunique(),'per month',round(len(B)/36,1),'exits',B.why.value_counts(normalize=True).round(2).to_dict())
K[K.sector_check=='all'][['date','time','symbol','sector','side','flow','max_stop','max_days','e','S','T','g','net','b','why']].rename(columns={'e':'entry','S':'stop','T':'target','g':'gross','b':'days','why':'exit_reason'}).to_csv('hr3_trades.csv',index=False,float_format='%.5f')
