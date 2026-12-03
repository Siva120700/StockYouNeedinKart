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
START = int(np.searchsorted(dates, '2023-11-01'))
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
keep = []; tot = pos = 0
for D, hold, pct in itertools.product((1, -1), (0, 5), (.01, .02)):
    print(f'\n=== {"BUY" if D > 0 else "SELL"} | exit {"same day 15:15" if hold == 0 else "up to 5 days"} | stop min({pct:.0%}, 2-day) | RR>=1.5')
    for sect, fo in itertools.product(('all', 'daily', 'live', 'both', 'live-opposite'), (False, True)):
        q = sim(D, sect, fo, pct, hold); a, b = q[q.i < sp], q[q.i >= sp]
        nm = f'{sect}{" +flow" if fo else ""}'; print(f'{nm:20}', stat(a), '|', stat(b), flush=True)
        if sect in ('daily', 'live', 'both') and fo:
            tot += 1; pos += len(a) > 14 and len(b) > 14 and a.net.mean() > 0 and b.net.mean() > 0
            if len(q): print(f'{"":20} random same minute: net', ' | '.join(f'{v:.2f}' for v in control(q, D, hold)), '  exits', q.why.value_counts(normalize=True).round(2).to_dict())
        keep.append(q.assign(side='BUY' if D > 0 else 'SELL', hold=hold, max_stop=pct, sector_rule=sect, flow=fo))
print('\nsector+flow variants', tot, 'positive in both periods', pos)
# does waiting leave room? reward:risk available at the hourly entry, before the 1.5 filter
for D in (1, -1):
    q = sim(D, 'all', False, .01, 0, rr=-99); print('room left at entry as % of planned move', D, 'median', round(float(np.median([(r.T-r.e)*D/abs(r.T-SIG[D][0][r.i, r.j]) for r in q.itertuples()])), 2), 'share RR>=1.5', round(float((((q['T']-q.e)*D) >= 1.5*q.risk*q.e).mean()), 2))
K = pd.concat(keep); K['date'] = [dates[i] for i in K.i]; K['symbol'] = [cs[j] for j in K.j]; K['sector'] = K.symbol.map(lab); K['entry_time'] = [HM[k] for k in K.k]
K[K.sector_rule.isin(['daily', 'live', 'both'])][['date', 'entry_time', 'symbol', 'sector', 'side', 'sector_rule', 'flow', 'max_stop', 'hold', 'e', 'S', 'T', 'g', 'net', 'b', 'why']].rename(columns={'e': 'entry', 'S': 'stop', 'T': 'target', 'g': 'gross', 'b': 'days', 'why': 'exit_reason', 'hold': 'max_days'}).to_csv('hr_trades.csv', index=False, float_format='%.5f')
# next session plan from the last completed day
t = N-1; print('\nPLAN after', dates[t], 'sector scores', score.iloc[t].sort_values(ascending=False).round(0).to_dict()); rows = []
for j in range(J):
    D = G[t, j]
    if D == 0: continue
    lv = max(h[t, j], h[t-1, j]) if D > 0 else min(l[t, j], l[t-1, j]); pl = max(h[t-1, j], h[t-2, j]) if D > 0 else min(l[t-1, j], l[t-2, j])
    if (h[t, j] > pl) if D > 0 else (l[t, j] < pl): continue
    bd = min(o[t, j], c[t, j], o[t-1, j], c[t-1, j]) if D > 0 else max(o[t, j], c[t, j], o[t-1, j], c[t-1, j])
    S = max(lv*.99, bd) if D > 0 else min(lv*1.01, bd); T = lv*(1+D*MV[D][t, j]); R = abs(lv-S)
    # furthest entry that still leaves 1.5:1 with a 1% stop
    lim = T/(1+D*.015)
    rows.append((cs[j], lab[cs[j]], 'BUY' if D > 0 else 'SELL', c[t, j], lv, S, T, abs(T-lv)/R, lim))
P = pd.DataFrame(rows, columns='symbol sector side close trigger stop target rr worst_entry'.split()); print(P.sort_values(['side', 'sector', 'rr'], ascending=[True, True, False]).round(2).to_string(index=False))
P.round(2).to_csv('hr_plan.csv', index=False)
