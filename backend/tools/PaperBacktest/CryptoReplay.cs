using System.Globalization;
using System.Text;
using System.Text.Json;
using StockYouNeed.Application.Crypto;
using StockYouNeed.Domain;

/// <summary>
/// Replays the live crypto engine over past UTC days with Binance history: the same CryptoRules for setups, flow,
/// plan, sizing and exits. Entries use the minute's close plus 0.01% slippage instead of the live bid/ask.
/// </summary>
public static class CryptoReplay
{
    private sealed record Trade(string Strategy, int Lev, string Symbol, string Side, long EntryMs, decimal Entry, decimal Stop,
        decimal Target, decimal Notional, decimal Margin, long ExitMs, decimal Exit, string Why, decimal Pnl);

    private sealed record Sig(string Strategy, string Symbol, string Side, long Ms, decimal Entry, decimal Level, string Verdict,
        bool? Oi, bool? Agg, bool? Vol, decimal? Stop, decimal? Target);

    public static async Task RunAsync(IServiceProvider sp, int days, string outDir)
    {
        var m = sp.GetRequiredService<ICryptoMarket>();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        long Ms(DateOnly d) => new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeMilliseconds();
        var first = today.AddDays(-days);
        long start = Ms(first), end = Ms(today);
        var coins = CryptoRules.CoinList.ToList();
        Console.WriteLine($"Replay {first:yyyy-MM-dd} .. {today.AddDays(-1):yyyy-MM-dd} (UTC), {coins.Count} coins (fixed list)");

        var daily = new Dictionary<string, List<Candle>>();
        var min = new Dictionary<string, List<Candle>>();
        var q15 = new Dictionary<string, List<Candle>>();
        var gate = new SemaphoreSlim(2);
        await Task.WhenAll(coins.Select(async c =>
        {
            await gate.WaitAsync();
            try
            {
                var d = await m.KlinesAsync(c, "1d", 150, default);
                var ones = new List<Candle>();
                for (var t = start - 30 * 60_000L; t < end; t = ones.Count > 0 ? ones[^1].OpenMs + 60_000 : t)
                {
                    // 1500-candle pages weigh 10; pace well under Binance's 2400/min, which the live engine shares.
                    await Task.Delay(700);
                    List<Candle> page;
                    try { page = await m.KlinesAsync(c, "1m", 1500, default, t); }
                    catch (HttpRequestException e) when (e.Message.Contains("429")) { await Task.Delay(60_000); continue; }
                    if (page.Count == 0) break;
                    ones.AddRange(page.Where(x => x.OpenMs < end));
                    if (page[^1].OpenMs >= end - 60_000) break;
                }
                var qs = await m.KlinesAsync(c, "15m", 1500, default, start - 2 * 86_400_000L);
                lock (daily) { daily[c] = d; min[c] = ones; q15[c] = qs.Where(x => x.OpenMs < end).ToList(); }
            }
            finally { gate.Release(); }
        }));

        var oiCache = new Dictionary<string, List<(long T, decimal Oi)>>();
        async Task<List<decimal>> Oi(string c, long t)
        {
            if (!oiCache.TryGetValue(c, out var list))
            {
                list = [];
                for (var s = start - 3_600_000L; s < end; s += 500 * 300_000L)
                {
                    var url = $"https://fapi.binance.com/futures/data/openInterestHist?symbol={c}&period=5m&limit=500&startTime={s}&endTime={Math.Min(end, s + 500 * 300_000L)}";
                    using var doc = JsonDocument.Parse(await http.GetStringAsync(url));
                    list.AddRange(doc.RootElement.EnumerateArray().Select(x => (x.GetProperty("timestamp").GetInt64(),
                        decimal.Parse(x.GetProperty("sumOpenInterest").GetString()!, CultureInfo.InvariantCulture))));
                }
                oiCache[c] = list = list.DistinctBy(x => x.T).OrderBy(x => x.T).ToList();
            }
            return list.Where(x => x.T <= t).TakeLast(4).Select(x => x.Oi).ToList();
        }

        var sigs = new List<Sig>();
        foreach (var c in coins.Where(min.ContainsKey))
        for (var day = first; day < today; day = day.AddDays(1))
        {
            long d0 = Ms(day), d1 = d0 + 86_400_000L;
            var dbars = daily[c].Where(b => b.OpenMs < d0).ToList();
            var cross = CryptoRules.CrossSetups(c, dbars);
            var smc = CryptoRules.SmcSetups(c, dbars);
            var mins = min[c].Where(b => b.OpenMs >= d0 && b.OpenMs < d1).ToList();
            var fired = new List<(CryptoSetup S, long T, decimal Px)>();
            foreach (var s in cross.Where(s => s.Strategy == CryptoRules.FreshCross))
            {
                var dir = s.Side == SignalSides.Buy ? 1 : -1;
                for (var i = 1; i < mins.Count; i++)
                    if ((mins[i].Close - s.Level) * dir > 0 && (mins[i - 1].Close - s.Level) * dir <= 0)
                    {
                        fired.Add((s, mins[i].CloseMs + 1, mins[i].Close));
                        break;
                    }
            }
            var quarters = q15[c].Where(b => b.OpenMs >= d0 && b.OpenMs < d1).ToList();
            foreach (var s in cross.Where(s => s.Strategy == CryptoRules.Cross15m))
                for (var i = 0; i < quarters.Count; i++)
                    if (CryptoRules.FirstCloseBeyond(s, quarters.Take(i + 1).ToList()))
                    {
                        var next = min[c].FirstOrDefault(b => b.OpenMs > quarters[i].CloseMs);
                        if (next is not null) fired.Add((s, next.OpenMs, next.Open));
                        break;
                    }
            foreach (var s in smc)
            {
                var tr = new CryptoSmcTracker(s, DateTimeOffset.FromUnixTimeMilliseconds(d0));
                foreach (var b in mins)
                    if (tr.Next(b.Close, DateTimeOffset.FromUnixTimeMilliseconds(b.CloseMs + 1))) { fired.Add((s, b.CloseMs + 1, b.Close)); break; }
                    else if (tr.Done) break;
            }
            foreach (var (ps, pt, _) in fired.Where(f => CryptoRules.RetestOf(f.S.Strategy) is not null).ToList())
            {
                var tr = new CryptoRetestTracker(ps, pt - pt % (ps.Strategy == CryptoRules.Cross15m ? 900_000 : 60_000));
                foreach (var b in (tr.Quarter ? q15[c] : min[c]).Where(b => b.OpenMs >= tr.ArmedMs))
                {
                    if (tr.Feed(b) is not { } e) { if (tr.Done) break; continue; }
                    var next = min[c].FirstOrDefault(x => x.OpenMs > b.CloseMs);
                    if (next is not null) fired.Add((e, next.OpenMs, tr.Quarter ? next.Open : b.Close));
                    break;
                }
            }
            foreach (var (s, t, px0) in fired)
            {
                var px = px0 * (s.Side == SignalSides.Buy ? 1.0001m : 0.9999m);
                var w = min[c].Where(b => b.CloseMs < t).TakeLast(15).ToList();
                var qs = q15[c].Where(b => b.CloseMs < t).TakeLast(97).ToList();
                if (qs.Count > 0) qs.RemoveAt(qs.Count - 1);
                var flow = CryptoRules.Flow(s.Side, w, await Oi(c, t), qs);
                var plan = CryptoRules.Plan(s, px, out var why);
                var verdict = why ?? (CryptoRules.NeedsFlow(s.Strategy)
                    ? flow.Passed switch { true => "entered", false => "flow_failed", null => "flow_not_judged" } : "entered");
                sigs.Add(new(s.Strategy, c, s.Side, t, px, s.Level, verdict, flow.OiOk, flow.AggressionOk, flow.VolumeOk, plan?.Stop, plan?.Target));
            }
        }

        // Each position's path is known from its entry, so wallets are filled in time order with exits settled as they come.
        (long Ms, decimal Px, string Why) PathOf(Sig s, int lev)
        {
            var buy = s.Side == SignalSides.Buy;
            var liq = CryptoRules.Liquidation(s.Side, s.Entry, lev);
            var until = Math.Min(end, s.Ms + CryptoRules.HoldDays(s.Strategy) * 86_400_000L);
            var last = s.Entry;
            foreach (var b in min[s.Symbol].Where(b => b.OpenMs >= s.Ms && b.OpenMs < until))
            {
                if (buy ? b.Low <= liq : b.High >= liq) return (b.CloseMs, liq, "liquidated");
                if (buy ? b.Low <= s.Stop : b.High >= s.Stop) return (b.CloseMs, s.Stop!.Value, "stop");
                if (buy ? b.High >= s.Target : b.Low <= s.Target) return (b.CloseMs, s.Target!.Value, "target");
                last = b.Close;
            }
            return (until, last, until >= end ? "open (marked)" : "time");
        }

        var trades = new List<Trade>();
        foreach (var strat in CryptoRules.Strategies)
        foreach (var lev in CryptoRules.Leverages)
        {
            var mine = new List<Trade>();
            foreach (var s in sigs.Where(x => x.Strategy == strat && x.Verdict == "entered").OrderBy(x => x.Ms))
            {
                var realized = mine.Where(p => p.ExitMs <= s.Ms).Sum(p => p.Pnl);
                var open = mine.Where(p => p.ExitMs > s.Ms).ToList();
                if (open.Any(p => p.Symbol == s.Symbol)) continue;
                var equity = CryptoRules.Capital + realized;
                var notional = CryptoRules.Notional(equity, open.Sum(p => p.Margin), lev, s.Entry, s.Stop!.Value);
                if (notional < 1000) continue;
                var (xm, xp, why) = PathOf(s, lev);
                var margin = Math.Round(notional / lev, 2);
                var pnl = why == "liquidated" ? -margin : CryptoRules.Pnl(s.Side, s.Entry, xp, notional);
                mine.Add(new(strat, lev, s.Symbol, s.Side, s.Ms, s.Entry, s.Stop.Value, s.Target!.Value, notional, margin, xm, xp, why, pnl));
            }
            trades.AddRange(mine);
        }

        var ist = TimeSpan.FromHours(5.5);
        string T(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(ist).ToString("dd MMM HH:mm");
        Console.WriteLine();
        foreach (var strat in CryptoRules.Strategies)
        {
            var ss = sigs.Where(x => x.Strategy == strat).ToList();
            Console.WriteLine($"== {strat}: {ss.Count} signals; " + string.Join(", ", ss.GroupBy(x => x.Verdict).Select(g => $"{g.Key} {g.Count()}")));
            foreach (var lev in CryptoRules.Leverages)
            {
                var t = trades.Where(x => x.Strategy == strat && x.Lev == lev).ToList();
                var pnl = t.Sum(x => x.Pnl);
                Console.WriteLine($"   {lev}x: {t.Count} trades, {t.Count(x => x.Pnl > 0)} won, P&L {pnl:+#,0;-#,0;0} => {CryptoRules.Capital + pnl:#,0} ({pnl / CryptoRules.Capital * 100:+0.00;-0.00}%)"
                    + "  by day " + string.Join(" ", t.GroupBy(x => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(x.EntryMs).UtcDateTime))
                        .OrderBy(g => g.Key).Select(g => $"{g.Key:dd-MMM}:{g.Sum(x => x.Pnl):+#,0;-#,0;0}")));
            }
            foreach (var x in trades.Where(x => x.Strategy == strat && x.Lev == 5).OrderBy(x => x.EntryMs))
                Console.WriteLine($"     {T(x.EntryMs)} {x.Side,-4} {x.Symbol,-14} in {x.Entry,-12:G6} out {x.Exit,-12:G6} {x.Why,-13} 5x {x.Pnl,8:+#,0;-#,0;0}  2x {trades.FirstOrDefault(y => y.Lev == 2 && y.Strategy == strat && y.Symbol == x.Symbol && y.EntryMs == x.EntryMs)?.Pnl,7:+#,0;-#,0;0}");
        }
        Directory.CreateDirectory(outDir);
        var csv = new StringBuilder("strategy,leverage,symbol,side,entry_ist,entry,stop,target,notional,exit_ist,exit,why,pnl\n");
        foreach (var x in trades) csv.AppendLine(string.Join(",", x.Strategy, x.Lev, x.Symbol, x.Side, T(x.EntryMs), x.Entry, x.Stop, x.Target, x.Notional, T(x.ExitMs), x.Exit, x.Why, x.Pnl));
        await File.WriteAllTextAsync(Path.Combine(outDir, "crypto_replay_trades.csv"), csv.ToString());
        var sc = new StringBuilder("strategy,symbol,side,time_ist,entry,level,verdict,oi,aggression,volume\n");
        foreach (var x in sigs.OrderBy(x => x.Ms)) sc.AppendLine(string.Join(",", x.Strategy, x.Symbol, x.Side, T(x.Ms), x.Entry, x.Level, x.Verdict, x.Oi, x.Agg, x.Vol));
        await File.WriteAllTextAsync(Path.Combine(outDir, "crypto_replay_signals.csv"), sc.ToString());
    }
}
