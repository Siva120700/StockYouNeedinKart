using System.Collections.Concurrent;
using Dapper;
using StockYouNeed.Application.Abstractions;
using StockYouNeed.Application.Paper;
using StockYouNeed.Application.Services;
using StockYouNeed.Application.Signals;
using StockYouNeed.Domain;

/// <summary>Hourly liquidity rules in the Rs 3,00,000 wallet, live settings, completed daily candles only.</summary>
static class LiquidityTest
{
    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

    public static async Task SyncAsync(IServiceProvider sp)
    {
        var angel = sp.GetRequiredService<IAngelMarketDataClient>();
        var db = sp.GetRequiredService<IDbConnectionFactory>();
        var tokens = await sp.GetRequiredService<IInstrumentRepository>().GetActiveTokensForUniversesAsync();
        var end = PaperTradingService.LastCompleteDate(DateTimeOffset.UtcNow).ToDateTime(new TimeOnly(15, 30));
        using var conn = db.CreateConnection();
        var done = (await conn.QueryAsync<Guid>(
            "SELECT instrument_id FROM paper_bars WHERE interval='1h' GROUP BY 1 HAVING max(bar_time) >= @d", new { d = end.AddDays(-1).ToUniversalTime() })).ToHashSet();
        var failed = new List<string>();
        foreach (var t in tokens.Where(t => !done.Contains(t.InstrumentId)))
        {
            var all = new List<AngelCandle>();
            // Newest last, so an interrupted symbol is not mistaken for a finished one.
            foreach (var back in new[] { 1170, 780, 390 })
            {
                IReadOnlyList<AngelCandle> c = [];
                for (var a = 0; a < 5 && c.Count == 0; a++)
                {
                    if (a > 0) await Task.Delay(TimeSpan.FromSeconds(2 << a));
                    // Stocks listed recently legitimately have no old chunk: try old chunks twice only.
                    if (back > 390 && a > 1) break;
                    try { c = await angel.GetHourlyCandlesAsync(t.Exchange, t.SymbolToken, end.Date.AddDays(-back), back == 390 ? end : end.Date.AddDays(-back + 390)); }
                    catch (Exception ex) { Console.WriteLine($"{t.AppSymbol}: {ex.Message}"); }
                }
                if (c.Count == 0) Console.WriteLine($"empty {t.AppSymbol} -{back}d");
                all.AddRange(c);
            }
            if (all.Count == 0) { failed.Add(t.AppSymbol); continue; }
            var rows = all.Where(c => c.BarTime is not null && c.Open > 0 && c.Low > 0)
                .GroupBy(c => c.BarTime!.Value.UtcDateTime).Select(g => (T: g.Key, C: g.Last())).ToList();
            await conn.ExecuteAsync("""
                INSERT INTO paper_bars SELECT @id, '1h', x.* FROM unnest(@t, @o, @h, @l, @c, @v) AS x
                ON CONFLICT DO NOTHING
                """, new
            {
                id = t.InstrumentId, t = rows.Select(r => r.T).ToArray(), o = rows.Select(r => r.C.Open).ToArray(),
                h = rows.Select(r => Math.Max(r.C.High, Math.Max(r.C.Open, r.C.Close))).ToArray(),
                l = rows.Select(r => Math.Min(r.C.Low, Math.Min(r.C.Open, r.C.Close))).ToArray(),
                c = rows.Select(r => r.C.Close).ToArray(), v = rows.Select(r => r.C.Volume).ToArray()
            });
        }
        Console.WriteLine($"hourly sync done; failed {string.Join(",", failed)}");
    }

    /// <summary>Refetch stretches where a stock has daily candles but no hourly ones.</summary>
    public static async Task RepairAsync(IServiceProvider sp)
    {
        var angel = sp.GetRequiredService<IAngelMarketDataClient>();
        var tokens = (await sp.GetRequiredService<IInstrumentRepository>().GetActiveTokensForUniversesAsync()).ToDictionary(t => t.InstrumentId);
        using var conn = sp.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        var gaps = (await conn.QueryAsync<(Guid Id, DateTime D)>("""
            SELECT d.instrument_id, d.bar_time AT TIME ZONE 'UTC' FROM paper_bars d
            WHERE d.interval='1d' AND d.bar_time >= '2023-09-20' AND d.volume > 0
              AND NOT EXISTS (SELECT 1 FROM paper_bars h WHERE h.interval='1h' AND h.instrument_id=d.instrument_id
                AND h.bar_time >= d.bar_time AND h.bar_time < d.bar_time + interval '1 day')
            """)).Where(g => tokens.ContainsKey(g.Id)).GroupBy(g => g.Id).ToList();
        foreach (var g in gaps)
        {
            var t = tokens[g.Key];
            var days = g.Select(x => x.D.Date).Order().ToList();
            var got = 0;
            while (days.Count > 0)
            {
                var from = days[0];
                var block = days.TakeWhile(d => d < from.AddDays(390)).ToList();
                days.RemoveRange(0, block.Count);
                IReadOnlyList<AngelCandle> c = [];
                for (var a = 0; a < 5 && c.Count == 0; a++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(a == 0 ? 1 : 2 << a));
                    try { c = await angel.GetHourlyCandlesAsync(t.Exchange, t.SymbolToken, from, block[^1].AddHours(15.5)); }
                    catch (Exception ex) { Console.WriteLine($"{t.AppSymbol}: {ex.Message}"); }
                }
                foreach (var x in c.Where(x => x.BarTime is not null && x.Open > 0 && x.Low > 0))
                    got += await conn.ExecuteAsync(
                        "INSERT INTO paper_bars VALUES (@id,'1h',@t,@o,@h,@l,@c,@v) ON CONFLICT DO NOTHING",
                        new { id = t.InstrumentId, t = x.BarTime!.Value.UtcDateTime, o = x.Open, h = Math.Max(x.High, Math.Max(x.Open, x.Close)), l = Math.Min(x.Low, Math.Min(x.Open, x.Close)), c = x.Close, v = x.Volume });
            }
            Console.WriteLine($"repair {t.AppSymbol}: {g.Count()} days missing, {got} bars added");
        }
        Console.WriteLine("repair done");
    }

    public static async Task RunAsync(IServiceProvider sp, string[] rules)
    {
        var u = await sp.GetRequiredService<IPaperRepository>().LoadDailyAsync();
        using var conn = sp.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        var raw = (await conn.QueryAsync<(Guid Id, DateTime T, decimal O, decimal H, decimal L, decimal C, long V)>(
            "SELECT instrument_id, bar_time, open, high, low, close, volume FROM paper_bars WHERE interval='1h' ORDER BY bar_time")).ToList();
        var byId = raw.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.Select(r => new MarketIntradayBarRow
        {
            InstrumentId = r.Id, Interval = "1h", BarTime = new DateTimeOffset(r.T.ToUniversalTime(), TimeSpan.Zero).ToOffset(Ist),
            Open = r.O, High = r.H, Low = r.L, Close = r.C, Volume = r.V
        }).ToArray());
        Console.WriteLine($"{byId.Count} stocks, {raw.Count} hourly bars, {raw[0].T:yyyy-MM-dd}..{raw[^1].T:yyyy-MM-dd}");
        Console.WriteLine("bars per IST start time: " + string.Join(" ", byId.Values.SelectMany(b => b).GroupBy(b => b.BarTime.ToString("HH:mm")).OrderBy(g => g.Key).Select(g => $"{g.Key}={g.Count()}")));

        var timeline = byId.Values.SelectMany(b => b).GroupBy(b => b.BarTime.DateTime).Where(g => g.Count() * 4 >= byId.Count)
            .OrderBy(g => g.Key).Select(g => (T: g.Key, Bars: g.ToDictionary(b => b.InstrumentId,
                b => new PaperBar(b.BarTime.DateTime, b.Open, b.High, b.Low, b.Close, b.Volume)))).ToList();
        var stocks = u.Stocks.Where(s => byId.ContainsKey(s.Id)).ToList();

        foreach (var rule in rules)
        {
            var bag = new ConcurrentBag<PaperSignal>();
            Parallel.ForEach(stocks, s =>
            {
                var bars = byId[s.Id];
                var token = new AngelTokenRow { InstrumentId = s.Id, AppSymbol = s.Symbol };
                u.SectorOf.TryGetValue(s.Id, out var sector);
                var seen = new HashSet<(DateOnly, string)>();
                for (var i = 119; i < bars.Length; i++)
                {
                    var t = bars[i].BarTime;
                    var date = DateOnly.FromDateTime(t.DateTime);
                    // Same 120-bar window as the live scan.
                    var win = new List<MarketIntradayBarRow>(120);
                    for (var k = i; k > i - 120; k--) win.Add(bars[k]);
                    var h4 = LiquidityAnalysisService.Aggregate4h(win);
                    if (h4.Count < 8) continue;
                    var daily = Before(s, date, rule == "v2" ? 80 : 10);
                    LiquiditySignalRow? g;
                    if (rule == "v2")
                    {
                        g = LiquidityV2Evaluator.TryEvaluate(Guid.Empty, Guid.Empty, date, token, win, h4, daily, null, false,
                            u.Nifty is null ? null : Before(u.Nifty, date, 80), new LiquidityV2Evaluator.Options(ActionableOnly: true));
                        if (g is not null)
                        {
                            var hasSector = g.ScoreReasons?.Any(r => r.Contains("sector", StringComparison.OrdinalIgnoreCase)) == true;
                            var ok = sector is not null && SectorConfirmation.IsConfirmed(g.Side, Before(sector, date, 10));
                            g.QualityScore += ok && !hasSector ? 10 : !ok && hasSector ? -10 : 0;
                            if (g.QualityScore < LiquidityV2Evaluator.MinQualityScore) g = null;
                        }
                    }
                    else
                        g = LiquidityAnalysisService.TryEvaluate(Guid.Empty, Guid.Empty, date, token, win, h4, daily, null, rule, actionableOnly: true);
                    // One setup per stock, side and day, as signal_outcomes enforces live.
                    if (g is null || !seen.Add((date, g.Side))) continue;
                    bag.Add(new PaperSignal(s.Id, s.Symbol, "liquidity_" + rule, g.Side, t.DateTime, g.EntryPrice, g.InitialStopLoss,
                        g.TargetT1, rule == "v2" ? g.QualityScore : g.RelativeVolume, PaperEntry.NextOpen, 40));
                }
            });
            var sig = bag.ToList();
            var by = sig.GroupBy(x => x.Time).ToDictionary(g => g.Key, g => g.ToList());
            Console.WriteLine($"=== {rule}: {sig.Count} setups, buy {sig.Count(x => x.Side == SignalSides.Buy)}, stop<=2%: {100.0 * sig.Count(x => TradeRules.Allows(x.Side, x.Entry, x.Stop)) / Math.Max(1, sig.Count):F0}%, has target {100.0 * sig.Count(x => x.Target != null) / Math.Max(1, sig.Count):F0}%, median stop {sig.Select(x => TradeRules.StopPct(x.Side, x.Entry, x.Stop)).Order().ElementAtOrDefault(sig.Count / 2):F2}%");
            foreach (var (label, a, z) in new[] { ("earlier", new DateTime(2023, 10, 1), new DateTime(2025, 1, 1)), ("2025-26", new DateTime(2025, 1, 1), new DateTime(2027, 1, 1)) })
            {
                void Run(string name, PaperConfig cfg, Func<PaperSignal, PaperSignal?> f)
                {
                    var s = new PaperState { Cash = cfg.Capital };
                    foreach (var (t, b) in timeline.Where(x => x.T >= a && x.T < z))
                        PaperEngine.Step(s, cfg, t, b, (by.TryGetValue(t, out var l) ? l : []).Select(f).OfType<PaperSignal>());
                    if (s.Equity.Count == 0) { Console.WriteLine($"{label} no data"); return; }
                    var p = PaperStats.From(s, cfg.Capital);
                    var same = s.Trades.Count(x => x.EntryTime.Date == x.ExitTime.Date);
                    Console.WriteLine($"{label,-8} {name,-30} ret {p.ReturnPct,7:F1}% dd {p.MaxDrawdownPct,5:F1}% n {p.Trades,5} win {p.WinRatePct,5:F1}% pf {p.ProfitFactor,5:F2} R {p.AvgR,6:F3} [{p.AvgRCiLow:F3},{p.AvgRCiHigh:F3}] chg {p.Charges,7:F0} same-day {same}");
                }
                bool Rr(PaperSignal x) => x.Target is decimal t && Math.Abs(t - x.Entry) >= Math.Abs(x.Entry - x.Stop);
                Run("2% rule", new(), x => x);
                Run("no 2% rule", new() { MaxStopPct = 100 }, x => x);
                Run("2% rule, R:R>=1", new(), x => Rr(x) ? x : null);
                Run("2% rule, zero cost", new() { ChargeCosts = false, SlippageBps = 0 }, x => x);
                Run("2% rule, limit at entry", new(), x => x with { Mode = PaperEntry.Limit });
                Run("2% rule, regime on", new(), x => u.RiskOn(Prev(u, DateOnly.FromDateTime(x.Time))) ? x : null);
                {
                    var cfg = new PaperConfig();
                    var tl = timeline.Where(x => x.T >= a && x.T < z).ToList();
                    decimal Ret(Func<DateTime, Dictionary<Guid, PaperBar>, IEnumerable<PaperSignal>> f)
                    {
                        var st = new PaperState { Cash = cfg.Capital };
                        foreach (var (t, b) in tl) PaperEngine.Step(st, cfg, t, b, f(t, b));
                        return PaperStats.From(st, cfg.Capital).ReturnPct;
                    }
                    var actual = Ret((t, _) => by.TryGetValue(t, out var l) ? l : []);
                    var rets = Enumerable.Range(1, 100).AsParallel().Select(seed =>
                    {
                        var rnd = new Random(seed);
                        return Ret((t, b) =>
                        {
                            if (!by.TryGetValue(t, out var l)) return [];
                            var pool = b.ToArray();
                            rnd.Shuffle(pool);
                            return l.Where(x => x.Side == SignalSides.Buy).Take(pool.Length).Select((x, k) => x with
                            {
                                InstrumentId = pool[k].Key, Entry = x.Entry * (pool[k].Value.Close / b.GetValueOrDefault(x.InstrumentId, pool[k].Value).Close),
                                Stop = x.Stop * (pool[k].Value.Close / b.GetValueOrDefault(x.InstrumentId, pool[k].Value).Close),
                                Target = x.Target * (pool[k].Value.Close / b.GetValueOrDefault(x.InstrumentId, pool[k].Value).Close)
                            }).ToList();
                        });
                    }).Order().ToList();
                    Console.WriteLine($"{label,-8} placebo: actual {actual:F1}% vs mean {rets.Average():F1}% p5 {rets[4]:F1}% p95 {rets[94]:F1}% | beats {rets.Count(x => x < actual)}/100");
                }
                Run("2% sells only, hypothetical", new() { AllowShort = true }, x => x.Side == SignalSides.Sell ? x : null);
            }
        }
    }

    private static DateOnly Prev(PaperUniverse u, DateOnly d)
    {
        var i = u.Dates.BinarySearch(d);
        if (i < 0) i = ~i;
        return u.Dates[Math.Max(0, i - 1)];
    }

    /// <summary>Daily bars strictly before the date: the same-day candle is not finished yet.</summary>
    private static List<MarketBarRow> Before(PaperSeries s, DateOnly date, int take)
    {
        int lo = 0, hi = s.Bars.Length;
        while (lo < hi)
        {
            var m = (lo + hi) / 2;
            if (s.Bars[m].TradeDate < date) lo = m + 1;
            else hi = m;
        }
        return lo == 0 ? [] : s.NewestFirst(lo - 1, take);
    }
}
