using StockYouNeed.Application.Paper;
using StockYouNeed.Application.SectorRotation;
using StockYouNeed.Application.Services;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.OrderFlow;

public sealed record FlowSample(
    DateTimeOffset Time, decimal Ltp, long Volume, long Oi, decimal? Bid, decimal? Ask, decimal? Spot);

public enum FlowEntry { Cross, Retest, Open }

/// <summary>A stock to watch today. Levels are cash prices, from completed sessions only.</summary>
public sealed record FlowSetup(
    Guid InstrumentId, string Symbol, string Side, string Sector, int SectorScore,
    decimal Level, decimal Stop, decimal MovePct,
    string Strategy = FlowRules.FreshCross, FlowEntry Entry = FlowEntry.Cross);

public sealed record FlowChecks(bool? Oi, bool? Aggression, bool? Volume, bool? Sector)
{
    /// <summary>
    /// OI is mandatory, plus any two of the other three. While volume has no baseline (the first recorded days),
    /// both of the other two must pass. Null when the data cannot decide it.
    /// </summary>
    public bool? Passed
    {
        get
        {
            if (Oi is null) return null;
            if (Oi is false) return false;
            if (Volume is null)
                return Aggression is false || Sector is false ? false : Aggression is true && Sector is true ? true : null;
            bool?[] rest = [Aggression, Volume, Sector];
            if (rest.Count(x => x is true) >= 2) return true;
            return rest.Count(x => x is false) >= 2 ? false : null;
        }
    }
}

/// <summary>
/// Cut-offs were frozen before any data was collected. Changing one must bump <see cref="Version"/> so old and new
/// results are never pooled.
/// </summary>
public static class FlowRules
{
    /// <summary>2: fresh cross trades without the order-flow filter; unknown volume needs both other checks.</summary>
    /// <summary>3: hourly cross judged on 15-minute closes instead of 1-hour closes.</summary>
    public const int Version = 4;
    // 4: sector agreement = the sector's average 15-minute price move points the trade's way.
    public const string FreshCross = "fresh_cross";
    public const int WindowMinutes = 15;
    public const decimal AggressionShare = 0.60m;
    public const decimal VolumeMultiple = 1.5m;
    public const int MinSectorStocks = 3;
    public const int MaxHoldDays = 20;
    /// <summary>Taxes, exchange fees and brokerage, round trip. The spread is paid through bid/ask fills.</summary>
    public const decimal ChargesPct = 0.07m;

    public static List<(string Sector, int Score)> SectorScores(
        PaperUniverse u, DateOnly date, IReadOnlyDictionary<Guid, string> sectorOf)
    {
        var ni = u.Nifty?.IndexOf(date) ?? -1;
        var nifty5 = ni >= 5 ? Pct(u.Nifty!, ni, 5) : 0m;
        var result = new List<(string Sector, int Score)>();
        foreach (var g in u.Stocks.Where(s => s.IndexOf(date) >= 21 && sectorOf.ContainsKey(s.Id))
                     .GroupBy(s => sectorOf[s.Id]))
        {
            var members = g.Select(s => (S: s, I: s.IndexOf(date))).ToList();
            if (members.Count < MinSectorStocks) continue;
            var flows = new decimal[20];
            var value = new decimal[20];
            for (var k = 0; k < 20; k++)
                foreach (var (s, i) in members)
                {
                    var at = i - 19 + k;
                    flows[k] += SectorRotationCalculator.DailyFlow(s.Bars[at], s.Bars[at - 1]);
                    value[k] += s.Bars[at].Close * s.Bars[at].Volume;
                }
            var (z, accel) = SectorRotationCalculator.FlowStats(flows);
            var avg = value.Average();
            var trend = 0;
            if (u.SectorOf.TryGetValue(members[0].S.Id, out var idx))
            {
                var ii = idx.IndexOf(date);
                if (ii >= 0) trend = SectorRotationCalculator.TrendScore(idx.NewestFirst(ii, 280));
            }
            result.Add((g.Key, SectorRotationCalculator.CompositeSectorScore(z, accel,
                members.Average(m => Pct(m.S, m.I, 5)) - nifty5,
                100m * members.Count(m => Pct(m.S, m.I, 1) > 0) / members.Count,
                trend, avg > 0 ? value[^1] / avg * 100m : 0)));
        }
        return result.OrderByDescending(x => x.Score).ThenBy(x => x.Sector, StringComparer.Ordinal).ToList();
    }

    /// <summary>Top two and bottom two sectors; both empty when there are too few to rank.</summary>
    public static (Dictionary<string, int> Score, HashSet<string> Buy, HashSet<string> Sell) Extremes(
        List<(string Sector, int Score)> scores) =>
        (scores.ToDictionary(x => x.Sector, x => x.Score),
            scores.Count < 4 ? [] : scores.Take(2).Select(x => x.Sector).ToHashSet(),
            scores.Count < 4 ? [] : scores.TakeLast(2).Select(x => x.Sector).ToHashSet());

    /// <summary>
    /// Every strategy: a trade whose stop is more than 2% from the entry is skipped, never tightened (the user's rule;
    /// the fresh cross was exempt until 4 Dec 2026). The 15-minute cross is tighter still, at 1%.
    /// </summary>
    public static bool StopAllowed(string strategy, string side, decimal entry, decimal stop) =>
        TradeRules.Allows(side, entry, stop, TradeRules.MaxStopPct);

    /// <summary>Top 2 sectors to buy, bottom 2 to sell; only stocks that did not cross on <paramref name="date"/>.</summary>
    public static List<FlowSetup> Setups(PaperUniverse u, DateOnly date, IReadOnlyDictionary<Guid, string> sectorOf)
    {
        var scores = SectorScores(u, date, sectorOf);
        var setups = new List<FlowSetup>();
        var (score, buy, sell) = Extremes(scores);
        foreach (var s in u.Stocks)
        {
            var i = s.IndexOf(date);
            if (i < 21 || !sectorOf.TryGetValue(s.Id, out var sec)) continue;
            if (!buy.Contains(sec) && !sell.Contains(sec)) continue;
            var up = buy.Contains(sec);
            MarketBarRow b0 = s.Bars[i], b1 = s.Bars[i - 1], b2 = s.Bars[i - 2];
            // Fresh: the last session itself must not have crossed its own two-day level.
            if (up ? b0.High > Math.Max(b1.High, b2.High) : b0.Low < Math.Min(b1.Low, b2.Low)) continue;
            var level = up ? Math.Max(b0.High, b1.High) : Math.Min(b0.Low, b1.Low);
            var stop = up ? Math.Min(b0.Close, b1.Close) : Math.Max(b0.Close, b1.Close);
            var recent = s.NewestFirst(i, 6);
            var move = (BreakoutSignalEvaluator.AvgDirectionalMovePct(recent, 3, up)
                        + BreakoutSignalEvaluator.AvgDirectionalMovePct(recent, 4, up)
                        + BreakoutSignalEvaluator.AvgDirectionalMovePct(recent, 5, up)) / 3m;
            if (move <= 0 || (up ? level <= stop : level >= stop)) continue;
            setups.Add(new(s.Id, s.Symbol, up ? SignalSides.Buy : SignalSides.Sell, sec, score[sec], level, stop, move));
        }
        return setups;
    }

    /// <summary>The samples spanning the last window, or null if recording does not cover all of it.</summary>
    public static List<FlowSample>? Window(IReadOnlyList<FlowSample> all)
    {
        if (all.Count == 0) return null;
        // Sweeps are a minute apart give or take a few seconds.
        var start = all[^1].Time.AddMinutes(-WindowMinutes).AddSeconds(20);
        var from = -1;
        for (var i = 0; i < all.Count; i++)
            if (all[i].Time <= start) from = i;
        if (from < 0 || (start - all[from].Time).TotalMinutes > 2) return null;
        var w = all.Skip(from).ToList();
        for (var i = 1; i < w.Count; i++)
            if ((w[i].Time - w[i - 1].Time).TotalMinutes > 4) return null;
        return w;
    }

    public static bool? OiOk(string side, List<FlowSample>? w)
    {
        if (w is null || w[0].Oi <= 0 || w[^1].Oi <= 0) return null;
        return FuturesBuildUp.Classify(w[^1].Ltp, w[0].Ltp, w[^1].Oi, w[0].Oi, null)
               == (side == SignalSides.Buy ? "long_buildup" : "short_buildup");
    }

    /// <summary>
    /// Share of volume that looks buyer-initiated. An estimate from one-minute snapshots: each minute's volume is
    /// assigned whole, by last price against the previous mid. It is not trade-by-trade order flow.
    /// </summary>
    public static decimal? BuyShare(List<FlowSample>? w)
    {
        if (w is null) return null;
        decimal buy = 0, sell = 0;
        for (var i = 1; i < w.Count; i++)
        {
            var v = w[i].Volume - w[i - 1].Volume;
            if (v <= 0) continue;
            var mid = w[i - 1].Bid is > 0 && w[i - 1].Ask is > 0
                ? (w[i - 1].Bid!.Value + w[i - 1].Ask!.Value) / 2m : w[i - 1].Ltp;
            if (w[i].Ltp > mid) buy += v;
            else if (w[i].Ltp < mid) sell += v;
        }
        return buy + sell > 0 ? buy / (buy + sell) : null;
    }

    public static bool? AggressionOk(string side, List<FlowSample>? w) =>
        BuyShare(w) is decimal b ? (side == SignalSides.Buy ? b : 1 - b) >= AggressionShare : null;

    public static bool? VolumeOk(List<FlowSample>? w, decimal? normal) =>
        w is null || normal is not > 0 ? null : w[^1].Volume - w[0].Volume >= normal.Value * VolumeMultiple;

    /// <summary>
    /// The sector agrees when its stocks' average price move over the window points the trade's way. Version 3 and
    /// earlier required 60% of the stocks to each show 60% aggressive volume, which passed under 10% of the time even
    /// on days when nearly every stock in the sector moved the same way.
    /// </summary>
    public static bool? SectorOk(string side, IEnumerable<List<FlowSample>?> peers)
    {
        var moves = peers.OfType<List<FlowSample>>()
            .Select(w => (A: w[0].Spot ?? w[0].Ltp, B: w[^1].Spot ?? w[^1].Ltp))
            .Where(x => x.A > 0).Select(x => x.B / x.A - 1).ToList();
        if (moves.Count < MinSectorStocks) return null;
        var avg = moves.Average();
        return avg == 0 ? null : side == SignalSides.Buy ? avg > 0 : avg < 0;
    }

    /// <summary>True when this sample crosses. The session's opening sample may itself be the cross (a gap).</summary>
    public static bool Crossed(FlowSetup s, FlowSample? prev, FlowSample now, TimeOnly istTime)
    {
        if (now.Spot is not decimal spot) return false;
        var d = s.Side == SignalSides.Buy ? 1 : -1;
        if ((spot - s.Level) * d <= 0) return false;
        return prev?.Spot is decimal p ? (p - s.Level) * d <= 0 : istTime < new TimeOnly(9, 18);
    }

    public static decimal Trail(string side, decimal stop, decimal close1, decimal close2, decimal basis) =>
        side == SignalSides.Buy ? Math.Max(stop, Math.Min(close1, close2) + basis)
            : Math.Min(stop, Math.Max(close1, close2) + basis);

    public static decimal NetPct(string side, decimal entry, decimal exit) =>
        Math.Round((side == SignalSides.Buy ? exit - entry : entry - exit) / entry * 100m - ChargesPct, 4);

    private static decimal Pct(PaperSeries s, int i, int n) =>
        s.Bars[i - n].Close > 0 ? (s.Bars[i].Close / s.Bars[i - n].Close - 1) * 100m : 0;
}
