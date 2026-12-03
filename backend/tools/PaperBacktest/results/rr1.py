s = open('smc.py').read(); exec(s[:s.index('SETUPS = [')])
import itertools
o, h, l, c = [x.values for x in (O, H, L, C)]; N, J = c.shape
um = ((H-C.shift())/C.shift()).clip(lower=0); dm = ((C.shift()-L)/C.shift()).clip(lower=0)
MV = {1: np.mean([sm(um, k).values for k in (3, 4, 5)], axis=0), -1: np.mean([sm(dm, k).values for k in (3, 4, 5)], axis=0)}
# flow estimate at the close before entry: sector inflow strong and accelerating, stock 5-day flow same direction
zl = pd.DataFrame(z[lab].values, C.index, cs).values; al = pd.DataFrame(acc[lab].values, C.index, cs).values
sf = ((ret*TV).rolling(5).sum()).values
FLOW = {1: (zl > 0) & (al > 0) & (sf > 0), -1: (zl < 0) & (al < 0) & (sf < 0)}
# hourly bars of the entry day, only where they agree with the daily candle
hd = pd.read_csv('h2.csv'); hd = hd[hd.symbol.isin(cs)].copy(); hd['d'] = hd.t.str[:10]
DI = {d: i for i, d in enumerate(dates)}; CJ = {x: j for j, x in enumerate(cs)}; HB = {}
for (sy, d), g in hd.groupby(['symbol', 'd'], sort=False):
    i, j = DI.get(d), CJ[sy]
    if i is None or len(g) < 6: continue
    if abs(g.high.max()/h[i, j]-1) < .003 and abs(g.low.min()/l[i, j]-1) < .003:
        HB[(i, j)] = g[['open', 'high', 'low', 'close']].values
print('entry days with usable hourly data', len(HB))
CAND = {}
for D in (1, -1):
    lev = np.full_like(c, np.nan); lev[1:] = np.maximum(h[1:], h[:-1]) if D > 0 else np.minimum(l[1:], l[:-1])
    X = np.zeros((N, J), bool); X[:-1] = (h[1:] > lev[:-1]) if D > 0 else (l[1:] < lev[:-1])
    own = np.zeros((N, J), bool); own[1:] = X[:-1]      # did day i itself cross?
    body = np.full_like(c, np.nan)
    lo_, hi_ = np.minimum(o, c), np.maximum(o, c)
    body[1:] = np.minimum(lo_[1:], lo_[:-1]) if D > 0 else np.maximum(hi_[1:], hi_[:-1])
    ex = np.full_like(c, np.nan); ex[1:] = np.minimum(l[1:], l[:-1]) if D > 0 else np.maximum(h[1:], h[:-1])
    CAND[(D,'body')] = (lev, X, own, body); CAND[(D,'lowhigh')] = (lev, X, own, ex)
SRC = {}
def sim(D, src, pct, rr, trail, cross, sect, mode):
    stop = 'tighter'
    lev, X, own, body = CAND[(D,src)]; mv = MV[D]; out = []
    mask = X.copy(); mask[:START] = False; mask[N-1] = False
    if cross == 'fresh': mask &= ~own
    if sect in ('aligned', 'aligned+flow'): mask &= G == D
    if sect == 'opposite': mask &= G == -D
    if sect == 'aligned+flow': mask &= FLOW[D]
    for j in range(J):
        nxt = -1
        for i in np.where(mask[:, j])[0]:
            if i < nxt or not c[i, j] > 0 or not o[i+1, j] > 0 or not body[i, j] > 0 or not mv[i, j] > 0: continue
            L0 = lev[i, j]; e = max(o[i+1, j], L0) if D > 0 else min(o[i+1, j], L0)
            two = e*(1-D*pct); bd = body[i, j]
            S = (min(two, bd) if D > 0 else max(two, bd)) if stop == 'wider' else (max(two, bd) if D > 0 else min(two, bd))
            R = (e-S)*D
            if R <= e*.001: continue
            if rr == 'filter':
                T = e*(1+D*mv[i, j])
                if (T-e)*D < 1.5*R: continue
            elif rr == 'set': T = e+D*1.5*R
            else: T = e*(1+D*mv[i, j])
            x = None; s_ = S; why = 'time'; last = e
            for k in range(i+1, min(N, i+21)):
                if not c[k, j] > 0: continue
                last = c[k, j]
                lk, hk = (l[k, j], h[k, j]) if D > 0 else (h[k, j], l[k, j])
                if k == i+1:
                    hs = (lk-S)*D <= 0; ht = (hk-T)*D >= 0
                    hb = HB.get((k, j)) if mode in ('hourly', 'strict') else None
                    if hb is not None and (hs or ht):
                        inn = False
                        for b in hb:
                            a_, f_ = (b[2], b[1]) if D > 0 else (b[1], b[2])
                            if not inn:
                                if (f_-L0)*D <= 0: continue
                                inn = True
                                # crossing hour: the target lies beyond the cross so it is certain; a stop touch counts only
                                # if the hour closed beyond it (an earlier low belongs to before the fill) -- unless it opened above
                                opened = (b[0]-L0)*D > 0
                                st_ = (a_-S)*D <= 0 and (opened or mode == 'strict' or (b[3]-S)*D <= 0)
                                if st_: x = S; why = 'stop'; break
                                if (f_-T)*D >= 0: x = T; why = 'target'; break
                                continue
                            if (a_-S)*D <= 0: x = S; why = 'stop'; break
                            if (f_-T)*D >= 0: x = T; why = 'target'; break
                    elif mode == 'best':
                        if ht: x = T; why = 'target'
                        elif hs and (c[k, j]-S)*D <= 0: x = S; why = 'stop'
                    else:
                        if hs: x = S; why = 'stop'
                        elif ht: x = T; why = 'target'
                    if x is not None: break
                    continue
                if trail:
                    b2 = body[k-1, j]
                    if b2 > 0: s_ = max(s_, b2) if D > 0 else min(s_, b2)
                if (o[k, j]-s_)*D <= 0: x = o[k, j]; why = 'stop'; break
                if (o[k, j]-T)*D >= 0: x = o[k, j]; why = 'target'; break
                if (lk-s_)*D <= 0: x = s_; why = 'stop'; break
                if (hk-T)*D >= 0: x = T; why = 'target'; break
            else:
                if k == N-1 and k-i < 20: continue
            if x is None: x = last
            g_ = D*(x/e-1); out.append((i, j, g_, g_-COST-(CARRY*(k-i) if D > 0 else 0), k-i, why, R/e, abs(T/e-1))); nxt = k
    return pd.DataFrame(out, columns='i j g net b why risk tgt'.split())
def stat(q):
    if len(q) < 10: return f'n {len(q):5}'.ljust(98)
    p = q.net; gg = (p-p.mean()).groupby(q.i//5).sum(); t = p.mean()/(np.sqrt((gg**2).sum())/len(p))
    return (f'n {len(q):5} win {100*(p>0).mean():3.0f}% gross {100*q.g.mean():6.2f} net {100*p.mean():6.2f} t {t:5.1f} PF {p[p>0].sum()/-p[p<=0].sum():4.2f} '
            f'stop {100*q.risk.median():.1f}% tgt {100*q.tgt.median():.1f}% worst {100*p.min():.0f}%').ljust(98)
def show(nm, q): print(f'{nm:58}', stat(q[q.i < sp]), '|', stat(q[q.i >= sp]), flush=True)

START = int(np.searchsorted(dates, '2023-10-01')); keep=[]; n_=0; good={'hourly':[], 'strict':[]}
for D in (1,-1):
  nm='BUY' if D>0 else 'SELL'
  for src in ('body','lowhigh'):
    print(' ',chr(10),'===',nm,'stop = min(1%, 2-day',src+'), RR>=1.5')
    for cross,sect,trail in [(a,b,False) for a in ('all','fresh') for b in ('all','aligned','aligned+flow','opposite')]+[('all','aligned+flow',True),('fresh','aligned+flow',True)]:
        for md in ('hourly','strict'):
            q=sim(D,src,.01,'filter',trail,cross,sect,md); show(f'{nm} {src} {"trail" if trail else "fixed"} {cross} {sect} {md}',q)
            if sect=='aligned+flow':
                a,b=q[q.i<sp].net,q[q.i>=sp].net
                if len(a)>19 and len(b)>19 and a.mean()>0 and b.mean()>0: good[md].append((nm,src,trail,cross))
                q['same']=q.b==1; print('     exits',q.why.value_counts(normalize=True).round(2).to_dict(),'entry-day exit',round(float(q.same.mean()),2),'RR med',round(float((q.tgt/q.risk).median()),2),'hourly resolved',round(float(np.mean([(i+1,j) in HB for i,j in zip(q.i,q.j)])),2),'gross lead needed 0.16')
                keep.append(q.assign(side=nm,stop_source=src,trail=trail,cross=cross,entry_hour=md))
    # cost sensitivity and 2% comparison, same filters
    q=sim(D,src,.01,'filter',False,'all','aligned+flow','hourly'); print('   net at cost 0.12 / 0.16 / 0.22:',[[round(100*(p.net+COST-k).mean(),2) for k in (.0012,.0016,.0022)] for p in (q[q.i<sp],q[q.i>=sp])])
    show('   2% version, same period',sim(D,src,.02,'filter',False,'all','aligned+flow','hourly'))
    # placebo: random candidates from the same sectors, same day, market entry at open with the same stop/target percentages
    rng=np.random.default_rng(1); out=[]
    for t_ in q.itertuples():
        pool=np.where((G[t_.i]==D)&(o[t_.i+1]>0))[0]
        for j in rng.choice(pool,3):
            e=o[t_.i+1,j]; S=e*(1-D*t_.risk); T=e*(1+D*t_.tgt); x=None
            for k in range(t_.i+1,min(N,t_.i+21)):
                lk,hk=(l[k,j],h[k,j]) if D>0 else (h[k,j],l[k,j])
                if k>t_.i+1 and (o[k,j]-S)*D<=0: x=o[k,j];break
                if k>t_.i+1 and (o[k,j]-T)*D>=0: x=o[k,j];break
                if k==t_.i+1 and (k,j) in HB:
                    for b in HB[(k,j)]:
                        a_,f_=(b[2],b[1]) if D>0 else (b[1],b[2])
                        if (a_-S)*D<=0: x=S;break
                        if (f_-T)*D>=0: x=T;break
                    if x is not None: break
                    continue
                if (lk-S)*D<=0: x=S;break
                if (hk-T)*D>=0: x=T;break
            if x is None: x=c[k,j]
            out.append((t_.i,D*(x/e-1)-COST-(CARRY*(k-t_.i) if D>0 else 0)))
    P=pd.DataFrame(out,columns='i net'.split()); print('   random stocks, same sectors/day/stop/target: net',round(100*P[P.i<sp].net.mean(),2),'|',round(100*P[P.i>=sp].net.mean(),2))
print(' ',chr(10),'positive in both periods (aligned+flow, of 8):',{k:len(v) for k,v in good.items()},good)
K=pd.concat(keep); K['date']=[dates[i+1] for i in K.i]; K['symbol']=[cs[j] for j in K.j]
K[['date','symbol','side','stop_source','trail','cross','entry_hour','g','net','risk','tgt','b','why']].rename(columns={'g':'gross','risk':'stop_pct','tgt':'target_pct','b':'days','why':'exit_reason'}).to_csv('rr1_trades.csv',index=False,float_format='%.5f')
