import re, sys, json, numpy as np, pandas as pd
exec(open('t0.py').read())   # daily O,H,L,C,V (F&O stocks), n (Nifty close), dates, sm, COST, CARRY, sp, st
src = open('f:/StockYouNeedinKart/backend/src/StockYouNeed.Application/Services/UniverseSeedService.cs', encoding='utf-8').read()
m = dict(re.findall(r'\["([^"]+)"\] = "(NIFTY[A-Z]+)"', src))
cs = [c for c in C.columns if c in m]; print('daily stocks', len(cs), 'unmapped', [c for c in C.columns if c not in m])
O, H, L, C, V = [x[cs] for x in (O, H, L, C, V)]; lab = pd.Series({c: m[c] for c in cs}); TV = C*V; ret = C/C.shift()-1
gs = lambda x: x.T.groupby(lab).sum().T
gm = lambda x: x.T.groupby(lab).mean().T
fl = gs(ret*TV); z = (fl-fl.shift().rolling(19).mean())/fl.shift().rolling(19).std(); l20 = fl.rolling(20).mean()
acc = (fl.rolling(5).mean()-l20)/l20.abs()*100
rs = (gm(C/C.shift(5)-1)*100).sub((n/n.shift(5)-1)*100, axis=0); br = gm((ret > 0).astype(float))*100
tv_ = gs(TV); ve = tv_/tv_.rolling(20).mean()*100
idx = (1+gm(ret).fillna(0)).cumprod(); e20, e50, e200 = [idx.ewm(span=k).mean() for k in (20, 50, 200)]
d_ = idx.diff(); rsi14 = 100*d_.clip(lower=0).rolling(14).sum()/d_.abs().rolling(14).sum()
tr_ = 30*(idx > e20)+30*(e20 > e50)+30*(e50 > e200)+10*(rsi14 > 55)
cl = lambda x: x.clip(0, 100)
score = .25*cl((z+2)*25)+.2*cl(acc+50)+.2*cl((rs+5)*10)+.15*br+.1*tr_+.1*cl(ve)
big = lab.value_counts(); score = score[[s for s in score.columns if big[s] >= 3]]
rk = score.rank(axis=1, ascending=False, method='first'); NS = score.shape[1]
G = np.zeros(C.shape, int)      # +1 top-2 sector, -1 bottom-2, at that day's close
for j, c in enumerate(cs):
    if lab[c] in rk.columns: G[:, j] = np.where(rk[lab[c]] <= 2, 1, np.where(rk[lab[c]] > NS-2, -1, 0))

SETUPS = ['1 Sweep + reclaim', '2 BOS + order block', '3 BOS + FVG', '4 CHoCH + FVG', '5 Full: sweep+break+FVG']

def events(o, h, l, c, k, look):
    """Bullish events for one series: (setup, signal bar, limit price or None, stop)."""
    N = len(c); ev = []; sh = sl = None; state = 0; last_sweep = -999; sweep_lo = 0.0; shi = -1
    for i in range(2*k, N):
        p = i-k   # pivot confirmed only now
        if h[p] == h[p-k:i+1].max(): sh = h[p]; shi = p
        if l[p] == l[p-k:i+1].min(): sl = l[p]
        if sl is not None and l[i] < sl:
            if c[i] > sl:
                ev.append((0, i, None, l[i])); last_sweep = i; sweep_lo = l[i]
            else: state = -1
            sl = None
        if sh is not None and c[i] > sh:
            choch = state == -1; state = 1; sh = None
            a = max(0, i-look)
            ob = next((q for q in range(i-1, a, -1) if c[q] < o[q]), None)
            if ob is not None and not choch: ev.append((1, i, h[ob], l[ob]))
            fv = next((q for q in range(i, a+2, -1) if l[q] > h[q-2]), None)
            if fv is not None:
                ev.append((3 if choch else 2, i, l[fv], l[fv-2]))
                if i-last_sweep <= look and sweep_lo < l[fv]: ev.append((4, i, l[fv], sweep_lo))
    return ev

def trade(o, h, l, c, i, lim, stop, hold, wait, rr=2.0):
    """Bullish fill and exit. Returns (fill bar, exit bar, entry, exit, why) or None."""
    N = len(c); fill = None
    for k in range(i+1, min(N, i+1+(wait if lim is not None else 1))):
        if lim is None: e = o[k]; fill = k; break
        if l[k] <= lim: e = min(o[k], lim); fill = k; break
    if fill is None or e <= stop: return None
    R = e-stop; T = e+rr*R
    if R/e < .002: return None            # degenerate stop
    for k in range(fill, min(N, fill+hold)):
        if k > fill and o[k] <= stop: return fill, k, e, o[k], 'stop'
        if k > fill and o[k] >= T: return fill, k, e, o[k], 'target'
        if l[k] <= stop: return fill, k, e, stop, 'stop'
        # limit fills: the bar's high may precede the fill, so no target credit on the fill bar
        if (k > fill or lim is None) and h[k] >= T: return fill, k, e, T, 'target'
    k = min(N, fill+hold)-1
    if k-fill+1 < hold: return None       # still open at data end
    return fill, k, e, c[k], 'time'

def run(series, k, look, hold, wait, gate, bpd):
    """series: sym -> (o,h,l,c,t array of period index, j). gate(j,t)-> sector group known before the signal acts."""
    rows = []
    for s, (o, h, l, c, t, j) in series.items():
        for D in (1, -1):
            if D > 0: a = (o, h, l, c)
            else: M = 2*h.max(); a = (M-o, M-l, M-h, M-c)     # mirror: shorts use identical logic
            busy = {}
            for (su, i, lim, stop) in events(*a, k, look):
                if i < busy.get(su, -1): continue
                r = trade(*a, i, lim, stop, hold, wait)
                if r is None: continue
                f, x, e, xp, why = r; busy[su] = x
                real = e if D > 0 else M-e
                g = (xp-e)/real; days = (x-f)/bpd
                rows.append((su, D, s, t[i], t[f], gate(j, t[i])*D, g, g-COST-(CARRY*days if D > 0 else 0), (e-stop)/real, why, days))
    return pd.DataFrame(rows, columns='su D s ti tf grp g net risk why days'.split())

def stat(q, week):
    if len(q) < 20: return f'n {len(q):5}' + ' '*58
    p = q.net; gg = (p-p.mean()).groupby(week(q.tf)).sum(); t = p.mean()/(np.sqrt((gg**2).sum())/len(p))
    return (f'n {len(q):5} win {100*(p>0).mean():3.0f}% gross {100*q.g.mean():6.2f} net {100*p.mean():6.2f} t {t:5.1f} '
            f'PF {p[p>0].sum()/-p[p<=0].sum():4.2f} R {(p/q.risk).mean():6.2f} stop {100*q.risk.median():.1f}%')

def random_control(q, series, pos, hold, aligned, bpd, seed=1):
    """Same time, side, stop %, 2R and hold; random stock from the same aligned sectors, market entry at the fill bar."""
    rng = np.random.default_rng(seed); out = []
    for r in q.itertuples():
        pool = aligned(r.ti, r.D)
        if not pool: continue
        for _ in range(3):
            s = pool[rng.integers(len(pool))]; o, h, l, c, t, j = series[s]; i = pos[s].get(r.tf)
            if i is None or i < 1: continue
            if r.D > 0: a = (o, h, l, c)
            else: M = 2*h.max(); a = (M-o, M-l, M-h, M-c)
            x = trade(*a, i-1, None, a[0][i]-r.risk*o[i], hold, 1)
            if x: out.append((x[3]-x[2])/o[i]-COST-(CARRY*(x[1]-x[0])/bpd if r.D > 0 else 0))
    return np.mean(out)*100 if out else np.nan

def report(title, T, series, hold, bpd, week, periods, aligned):
    print(f'\n##### {title}: {len(T)} trades, all setups'); pos = {s: {tt: i for i, tt in enumerate(v[4])} for s, v in series.items()}
    for su, nm in enumerate(SETUPS):
        for D in (1, -1):
            q = T[(T.su == su) & (T.D == D)]
            print(f'-- {nm} {"BUY" if D > 0 else "SELL"}')
            for lb, f in (('sector-aligned', q.grp == 1), ('all sectors', q.grp > -9), ('opposite', q.grp == -1)):
                print(f'   {lb:15}' + ' | '.join(stat(q[f & pm(q)], week) for _, pm in periods))
            print('   random control  ' + ' | '.join(f'net {random_control(q[(q.grp==1)&pm(q)], series, pos, hold, aligned, bpd):6.2f}' for _, pm in periods))
    for D in (1, -1):
        q = T[T.D == D]; print('ALL SETUPS', 'BUY ' if D > 0 else 'SELL', 'aligned ', ' | '.join(stat(q[(q.grp == 1) & pm(q)], week) for _, pm in periods))
    q = T[T.grp == 1]; print('exit mix aligned', q.why.value_counts(normalize=True).round(2).to_dict(), 'days', round(q.days.mean(), 1), flush=True)

members = {(d, D): [c for j, c in enumerate(cs) if G[d, j] == D] for d in range(len(dates)) for D in (1, -1)}
# ---- daily
ser = {}
for j, s in enumerate(cs):
    ok = np.where(C[s].notna().values)[0]
    if len(ok) > 260: ser[s] = tuple(x[s].values[ok] for x in (O, H, L, C))+(ok, j)
T = run(ser, 3, 10, 20, 10, lambda j, t: G[t, j], 1)
T = T[T.ti >= st[0]]
alg = lambda t, D: [x for x in members[(t, D)] if x in ser]
report('DAILY', T, ser, 20, 1, lambda t: t//5, (('22H2-24', lambda q: q.ti < sp), ('25-26', lambda q: q.ti >= sp)), alg)

# ---- hourly
hd = pd.read_csv('h2.csv'); hd = hd[hd.symbol.isin(cs)].copy(); hd['d'] = hd.t.str[:10]; hd['hm'] = hd.t.str[11:16]
hd = hd[hd.hm.isin(['09:15', '10:15', '11:15', '12:15', '13:15', '14:15', '15:15'])]
lo = hd.groupby(['d', 'symbol']).agg(o=('open', 'first'), h=('high', 'max'), l=('low', 'min'), k=('close', 'size')).reset_index()
dd = pd.concat([x.stack().rename(nm) for nm, x in (('O', O), ('H', H), ('L', L))], axis=1).reset_index(); dd.columns = ['d', 'symbol', 'O', 'H', 'L']
x = lo.merge(dd, on=['d', 'symbol']); x['bad'] = ((x.h/x.H-1).abs() > .01) | ((x.l/x.L-1).abs() > .01)
print('\nhourly stocks', hd.symbol.nunique(), 'stock-days', len(x), 'full 7-bar days', round((x.k == 7).mean(), 3))
print('range differs >1% from daily, by year', x.groupby(x.d.str[:4]).bad.mean().round(4).to_dict())
by = x.groupby('symbol').bad.mean(); print('worst symbols', by.sort_values(ascending=False).head(8).round(2).to_dict())
good = set(by[by < .02].index); print('kept symbols (<2% bad days)', len(good))
DI = {d: i for i, d in enumerate(dates)}
hd = hd[hd.symbol.isin(good) & hd.d.isin(DI)].sort_values(['symbol', 't'])
tl = {t: i for i, t in enumerate(sorted(hd.t.unique()))}; day_of = np.array([DI[t[:10]] for t in sorted(tl)])
cj = {c: j for j, c in enumerate(cs)}; hs = {}
for s, g in hd.groupby('symbol'):
    if len(g) > 600: hs[s] = tuple(g[k].values.astype(float) for k in ('open', 'high', 'low', 'close'))+(g.t.map(tl).values, cj[s])
TH = run(hs, 5, 20, 35, 35, lambda j, t: G[day_of[t]-1, j], 7)      # previous day's sector rank
TH = TH[TH.ti > 400]
print('hourly from', dates[day_of[TH.ti.min()]])
report('HOURLY', TH, hs, 35, 7, lambda t: t//35, (('23-24', lambda q: pd.Series(day_of[q.ti], q.index) < sp), ('25-26', lambda q: pd.Series(day_of[q.ti], q.index) >= sp)),
       lambda t, D: [x for x in members[(day_of[t]-1, D)] if x in hs])
pd.concat([T.assign(tf_='1d', date=[dates[i] for i in T.ti]), TH.assign(tf_='1h', date=[dates[day_of[i]] for i in TH.ti])]).assign(setup=lambda q: q.su.map(dict(enumerate(SETUPS))),
    side=lambda q: q.D.map({1: 'BUY', -1: 'SELL'}), sector=lambda q: q.s.map(lab)).rename(columns={'tf_': 'timeframe', 's': 'symbol', 'grp': 'sector_alignment', 'g': 'gross', 'risk': 'stop_pct', 'why': 'exit_reason'})[
    ['timeframe', 'date', 'symbol', 'sector', 'setup', 'side', 'sector_alignment', 'gross', 'net', 'stop_pct', 'exit_reason', 'days']].to_csv('smc_trades.csv', index=False, float_format='%.5f')
