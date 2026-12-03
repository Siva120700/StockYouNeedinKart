using StockYouNeed.Application.Outcomes;
using StockYouNeed.Application.Paper;
using StockYouNeed.Application.Services;
using StockYouNeed.Application.TradeScore;
using StockYouNeed.Domain;

/// <summary>Compares the old per-signal backtest with executable fills. Windows were fixed before any result was seen.</summary>
static class Validation
{
    public static async Task RunAsync(IPaperRepository repo, string window, bool stopRuleOnly = false)
    {
        var u = await repo.LoadDailyAsync();
        var (from, to) = window == "test"
            ? (new DateOnly(2025, 1, 1), new DateOnly(2026, 11, 27))
            : (new DateOnly(2022, 7, 1), new DateOnly(2024, 12, 31));
        Console.WriteLine($"{window} {from:yyyy-MM-dd}..{to:yyyy-MM-dd}: {u.Stocks.Count} stocks, {u.Dates.Count} sessions, first {u.Dates[0]:yyyy-MM-dd}");
        foreach (var s in u.Stocks)
            for (var i = 1; i < s.Bars.Length; i++)
                if (Math.Abs(s.Bars[i].Open / s.Bars[i - 1].Close - 1) > 0.25m)
                    Console.WriteLine($"  jump {s.Symbol} {s.Bars[i].TradeDate:yyyy-MM-dd} {s.Bars[i - 1].Close}->{s.Bars[i].Open}");

        if (u.Nifty is { } n)
        {
            var x = n.Bars.Where(b => b.TradeDate >= from && b.TradeDate <= to).ToList();
            decimal pk = 0, dd = 0;
            foreach (var b in x)
            {
                pk = Math.Max(pk, b.Close);
                dd = Math.Max(dd, (pk - b.Close) / pk * 100);
            }
            Console.WriteLine($"Nifty buy&hold (price only): {(x[^1].Close / x[0].Open - 1) * 100:F1}% maxDD {dd:F1}%, risk-on {100.0 * u.Dates.Count(d => d >= from && d <= to && u.RiskOn(d)) / u.Dates.Count(d => d >= from && d <= to):F0}% of days");
        }
        var ew = u.Stocks.Select(s => s.Bars.Where(b => b.TradeDate >= from && b.TradeDate <= to).ToList())
            .Where(l => l.Count > 100).Average(l => l[^1].Close / l[0].Open - 1) * 100;
        Console.WriteLine($"Equal-weight today's universe (survivorship-biased): {ew:F1}%");

        if (!stopRuleOnly) Naive(u, from, to);

        var cache = new Dictionary<(string, DateOnly), PaperDecision>();
        PaperDecision Get(string s, DateOnly d) =>
            cache.TryGetValue((s, d), out var v) ? v : cache[(s, d)] = PaperStrategies.Evaluate(s, u, d);

        void Run(string label, PaperConfig cfg, Func<DateOnly, PaperDecision> f)
        {
            var st = PaperBacktester.Run(u, from, to, cfg, f);
            var p = PaperStats.From(st, cfg.Capital);
            Console.WriteLine($"{label,-36} ret {p.ReturnPct,7:F1}% cagr {p.CagrPct,6:F1}% dd {p.MaxDrawdownPct,5:F1}% n {p.Trades,5} win {p.WinRatePct,5:F1}% pf {p.ProfitFactor,5:F2} R {p.AvgR,6:F3} [{p.AvgRCiLow:F3},{p.AvgRCiHigh:F3}] chg {p.Charges,7:F0} open {st.Positions.Count}");
        }

        if (stopRuleOnly)
        {
            foreach (var s in PaperStrategies.All)
            {
                var buys = u.Dates.Where(d => d >= from && d <= to).SelectMany(d => Get(s, d).Entries).Where(e => e.Side == SignalSides.Buy).ToList();
                Console.WriteLine($"{s}: {buys.Count} buy setups, {100.0 * buys.Count(e => TradeRules.Allows(e.Side, e.Entry, e.Stop)) / Math.Max(1, buys.Count):F1}% within 2%");
                foreach (var pct in new[] { 100m, 2m })
                {
                    var c = PaperStrategies.ConfigFor(s);
                    c.MaxStopPct = pct;
                    Run(pct == 100 ? "  no limit" : "  skip if stop > 2%", c, d => Get(s, d));
                }
                // Not the requested rule: what happens if a wide stop is moved to 2% instead of skipping the trade.
                var f = PaperStrategies.ConfigFor(s);
                f.MaxStopPct = 2.5m;
                Run("  (variant) force stop to 2%", f, d => Get(s, d) is var g
                    ? new(g.Entries.Where(e => e.Side == SignalSides.Buy).Select(e => e with { Stop = Math.Max(e.Stop, e.Entry * 0.98m) }).ToList(), g.Exits) : g);
            }
            return;
        }

        Console.WriteLine("--- wallet Rs 3,00,000, next-bar fills, costs ---");
        foreach (var s in PaperStrategies.All) Run(s, PaperStrategies.ConfigFor(s), d => Get(s, d));
        Console.WriteLine("--- diagnostics on existing rules ---");
        foreach (var s in PaperStrategies.Existing)
        {
            Run(s + " zero cost", new PaperConfig { ChargeCosts = false, SlippageBps = 0 }, d => Get(s, d));
            Run(s + " limit at planned entry", new PaperConfig(),
                d => new(Get(s, d).Entries.Select(e => e with { Mode = PaperEntry.Limit }).ToList(), []));
            Run(s + " sells only, hypothetical", new PaperConfig { AllowShort = true },
                d => new(Get(s, d).Entries.Where(e => e.Side == SignalSides.Sell).ToList(), []));
        }
        Console.WriteLine("--- proposed, doubled slippage (10 bps) ---");
        foreach (var s in PaperStrategies.Proposed)
        {
            var c = PaperStrategies.ConfigFor(s);
            c.SlippageBps = 10;
            Run(s, c, d => Get(s, d));
        }

        // Survivorship control: same dates, score, stop/target distance and sizing, on random stocks from the same list.
        const int Seeds = 100;
        Console.WriteLine($"--- placebo: random stocks, {Seeds} seeds ---");
        foreach (var strat in new[] { "breakout", "signals_plus", "trend_breakout", "momentum_rotation" })
        {
            var cfg = PaperStrategies.ConfigFor(strat);
            var actual = PaperStats.From(PaperBacktester.Run(u, from, to, cfg, d => Get(strat, d)), cfg.Capital).ReturnPct;
            var rets = Enumerable.Range(1, Seeds).AsParallel().Select(seed =>
            {
                var rnd = new Random(seed);
                var st = PaperBacktester.Run(u, from, to, cfg, d =>
                {
                    var real = cache[(strat, d)];
                    var pool = u.Stocks.Where(x => x.IndexOf(d) >= 252).ToArray();
                    if (pool.Length == 0) return PaperDecision.Empty;
                    rnd.Shuffle(pool);
                    var e = real.Entries.Where(x => x.Side == SignalSides.Buy).Take(pool.Length).Select((x, k) =>
                    {
                        var c = pool[k].Bars[pool[k].IndexOf(d)].Close;
                        return x with
                        {
                            InstrumentId = pool[k].Id, Symbol = pool[k].Symbol, Entry = c, Stop = c * x.Stop / x.Entry,
                            Target = x.Target is decimal t ? c * t / x.Entry : null,
                            TrailDistance = x.TrailDistance is decimal td ? c * td / x.Entry : null
                        };
                    }).ToList();
                    // Rotation replaces its holdings monthly; keep a random 20 to mirror its turnover rule.
                    var exits = real.Exits.Count == 0 ? real.Exits
                        : real.Entries.Count == 0 ? real.Exits
                        : u.Stocks.Select(x => x.Id).Except(pool.Take(20).Select(x => x.Id)).ToHashSet();
                    return new PaperDecision(e, exits);
                });
                return PaperStats.From(st, cfg.Capital).ReturnPct;
            }).Order().ToList();
            Console.WriteLine($"{strat,-20} actual {actual,7:F1}% | placebo mean {rets.Average(),7:F1}% p5 {rets[4],7:F1}% p50 {rets[49],7:F1}% p95 {rets[94],7:F1}% | beats {rets.Count(x => x < actual)}/{Seeds}");
        }
    }

    /// <summary>Reproduces BacktestService's method (T1 only), then reprices the same signals at the next open. Gross.</summary>
    private static void Naive(PaperUniverse u, DateOnly from, DateOnly to)
    {
        Console.WriteLine("--- old backtester method vs the same signals bought at next open ---");
        foreach (var strat in new[] { "signals", "breakout" })
        foreach (var side in new[] { SignalSides.Buy, SignalSides.Sell })
        {
            int n = 0, win = 0, untouched = 0, dead = 0, realN = 0, realWin = 0;
            decimal r = 0, real = 0, gap = 0;
            foreach (var s in u.Stocks)
                for (var i = 60; i < s.Bars.Length - 20; i++)
                {
                    var d = s.Bars[i].TradeDate;
                    if (d < from || d > to) continue;
                    decimal e, sl, t;
                    if (strat == "signals")
                    {
                        var g = BreakoutSignalEvaluator.Evaluate(Guid.Empty, Guid.Empty, d, s.NewestFirst(i, 10));
                        if (g is null || g.Side != side) continue;
                        (e, sl, t) = (g.EntryPrice, g.InitialStopLoss, g.TargetT1!.Value);
                    }
                    else
                    {
                        var m = BreakoutConfirmationEvaluator.Evaluate(s.NewestFirst(i, 60));
                        if (m is not { Confirmed: true } || m.Side != side) continue;
                        e = m.Close;
                        (sl, t) = PaperStrategies.PatternLevels(m);
                    }
                    var fwd = s.Bars.Skip(i + 1).Take(20)
                        .Select(b => (b.High, b.Low, b.Close, (DateOnly?)b.TradeDate, (DateTimeOffset?)null)).ToList();
                    var o = OutcomeSimulator.Simulate(side, e, sl, t, null, null, fwd);
                    n++;
                    r += o.RMultiple ?? 0;
                    if (o.PnlPct > 0) win++;
                    var nx = s.Bars[i + 1];
                    var k = side == SignalSides.Buy ? 1 : -1;
                    if (nx.Low > e || nx.High < e) untouched++;
                    gap += (nx.Open / e - 1) * 100 * k;
                    if ((nx.Open - sl) * k <= 0 || (t - nx.Open) * k <= 0) { dead++; continue; }
                    var q = OutcomeSimulator.Simulate(side, nx.Open, sl, t, null, null, fwd);
                    // Percent P&L, not R: the planned risk for some patterns is a sliver and R would explode.
                    realN++;
                    real += q.PnlPct ?? 0;
                    if (q.PnlPct > 0) realWin++;
                }
            if (n == 0 || realN == 0) continue;
            Console.WriteLine($"{strat,-9}{side,-5} n {n,6} old: win {100m * win / n:F1}% avgR {r / n:F3} | next open {gap / n:F2}% worse; entry untouched next day {100m * untouched / n:F0}%; already past stop/target {100m * dead / n:F0}% | at next open: n {realN} win {100m * realWin / realN:F1}% avg P&L {real / realN:F3}% gross");
        }
    }
}
