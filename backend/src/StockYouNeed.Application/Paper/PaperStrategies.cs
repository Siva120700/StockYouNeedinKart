using StockYouNeed.Application.Services;
using StockYouNeed.Application.Signals;
using StockYouNeed.Application.TradeScore;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.Paper;

public sealed record PaperDecision(List<PaperSignal> Entries, HashSet<Guid> Exits)
{
    public static PaperDecision Empty => new([], []);
}

/// <summary>Daily strategies. Each sees bars up to and including <c>date</c> only.</summary>
public static class PaperStrategies
{
    /// <summary>The app's own rules, unchanged.</summary>
    public static readonly string[] Existing = ["signals", "momentum_v2", "momentum_v3", "breakout"];
    /// <summary>Alternatives under test.</summary>
    public static readonly string[] Proposed = ["signals_plus", "trend_breakout", "trend_pullback", "momentum_rotation"];
    public static IEnumerable<string> All => Existing.Concat(Proposed);

    /// <summary>Rotation is equal-weight with a wide disaster stop, so 1% risk sizing does not apply to it.</summary>
    public static PaperConfig ConfigFor(string strategy) => strategy == "momentum_rotation"
        ? new() { RiskPct = 4m, MaxOpenRiskPct = 40m, MaxPositions = 8, MaxAllocPct = 12.5m }
        : new();

    public static PaperDecision Evaluate(string strategy, PaperUniverse u, DateOnly date) => strategy switch
    {
        "signals" or "momentum_v2" or "momentum_v3" => AppBreakout(strategy, u, date),
        "breakout" => Pattern(u, date),
        "signals_plus" => SignalsPlus(u, date),
        "trend_breakout" => TrendBreakout(u, date),
        "trend_pullback" => TrendPullback(u, date),
        "momentum_rotation" => Rotation(u, date),
        _ => throw new ArgumentException($"Unknown paper strategy '{strategy}'.")
    };

    private static IEnumerable<(PaperSeries S, int I)> At(PaperUniverse u, DateOnly date, int minIndex)
    {
        foreach (var s in u.Stocks)
        {
            var i = s.IndexOf(date);
            if (i >= minIndex) yield return (s, i);
        }
    }

    private static DateTime Time(DateOnly d) => d.ToDateTime(TimeOnly.MinValue);

    private static PaperDecision AppBreakout(string strategy, PaperUniverse u, DateOnly date)
    {
        var d = PaperDecision.Empty;
        var v3 = strategy == "momentum_v3";
        Dictionary<Guid, decimal> p12 = [], p6 = [], p3 = [], liq = [];
        List<MarketBarRow>? nifty = null;
        if (v3)
        {
            var windows = At(u, date, 252).ToDictionary(x => x.S.Id, x => x.S.NewestFirst(x.I, 280));
            var h = MomentumUniverseRanker.BuildHorizonReturns(windows.Keys, windows);
            p12 = MomentumUniverseRanker.BuildPercentileMap(h, x => x.Mom12_1);
            p6 = MomentumUniverseRanker.BuildPercentileMap(h, x => x.Mom6_1);
            p3 = MomentumUniverseRanker.BuildPercentileMap(h, x => x.Mom3_1);
            liq = MomentumUniverseRanker.BuildLiquidityPercentiles(windows.Keys, windows);
            var ni = u.Nifty?.IndexOf(date) ?? -1;
            if (ni >= 0) nifty = u.Nifty!.NewestFirst(ni, 280);
        }

        foreach (var (s, i) in At(u, date, 60))
        {
            var bars = s.NewestFirst(i, v3 ? 280 : 120);
            var sig = BreakoutSignalEvaluator.Evaluate(Guid.Empty, Guid.Empty, date, bars);
            if (sig is null) continue;
            var score = s.Rvol(i);
            if (strategy == "momentum_v2")
            {
                if (MomentumScoreV2Evaluator.Score(sig.Side, bars) is not decimal v
                    || v < MomentumAnalysisService.MinMomentumScoreV2) continue;
                score = v;
            }
            else if (v3)
            {
                if (MomentumScoreV3Evaluator.Score(sig.Side, s.Id, bars, nifty, p12, p6, p3, liq) is not decimal v)
                    continue;
                score = v;
            }
            d.Entries.Add(new(s.Id, s.Symbol, strategy, sig.Side, Time(date),
                sig.EntryPrice, sig.InitialStopLoss, sig.TargetT1, score));
        }
        return d;
    }

    private static PaperDecision Pattern(PaperUniverse u, DateOnly date)
    {
        var d = PaperDecision.Empty;
        foreach (var (s, i) in At(u, date, 60))
        {
            var m = BreakoutConfirmationEvaluator.Evaluate(s.NewestFirst(i, 60));
            if (m is not { Confirmed: true }) continue;
            var (stop, target) = PatternLevels(m);
            d.Entries.Add(new(s.Id, s.Symbol, "breakout", m.Side, Time(date), m.Close, stop, target, m.VolumeRatio));
        }
        return d;
    }

    /// <summary>Same levels as BacktestService.ReplayBreakoutAsync.</summary>
    public static (decimal Stop, decimal Target) PatternLevels(BreakoutConfirmationEvaluator.Result m)
    {
        var buy = m.Side == SignalSides.Buy;
        var stop = buy ? (m.BreakoutLevel < m.Close ? m.BreakoutLevel : m.Close * 0.98m)
            : (m.BreakoutLevel > m.Close ? m.BreakoutLevel : m.Close * 1.02m);
        return (stop, m.Close + 2 * (m.Close - stop));
    }

    /// <summary>The 2-day breakout, bought only on a confirmed close with real volume in an uptrend; ATR stop, 2R target.</summary>
    private static PaperDecision SignalsPlus(PaperUniverse u, DateOnly date)
    {
        var d = PaperDecision.Empty;
        if (!u.RiskOn(date)) return d;
        foreach (var (s, i) in At(u, date, 200))
        {
            var b = s.Bars[i];
            if (b.Close <= s.HighestHigh(i - 2, i - 1) || s.Rvol(i) < 1.5m || b.Close <= s.Sma(i, 50)
                || s.Sma(i, 50) <= s.Sma(i, 200)) continue;
            // Sector must be above its 50-day average; stocks with no sector history are not rejected.
            if (u.SectorOf.TryGetValue(s.Id, out var sec))
            {
                var k = sec.IndexOf(date);
                if (k >= 50 && sec.Bars[k].Close <= sec.Sma(k, 50)) continue;
            }
            var risk = 2m * s.Atr(i);
            if (risk <= 0) continue;
            d.Entries.Add(new(s.Id, s.Symbol, "signals_plus", SignalSides.Buy, Time(date),
                b.Close, b.Close - risk, b.Close + 2 * risk, s.Rvol(i)));
        }
        return d;
    }

    private static PaperDecision TrendBreakout(PaperUniverse u, DateOnly date)
    {
        var d = PaperDecision.Empty;
        if (!u.RiskOn(date)) return d;
        foreach (var (s, i) in At(u, date, 200))
        {
            var b = s.Bars[i];
            if (b.Close <= s.HighestHigh(i - 50, i - 1) || s.Rvol(i) < 1.5m || b.Close <= s.Sma(i, 200)) continue;
            var atr = s.Atr(i);
            if (atr <= 0) continue;
            d.Entries.Add(new(s.Id, s.Symbol, "trend_breakout", SignalSides.Buy, Time(date),
                b.Close, b.Close - 2.5m * atr, null, s.Rvol(i), PaperEntry.NextOpen, 120, 3m * atr));
        }
        return d;
    }

    private static PaperDecision TrendPullback(PaperUniverse u, DateOnly date)
    {
        var d = PaperDecision.Empty;
        var on = u.RiskOn(date);
        foreach (var (s, i) in At(u, date, 200))
        {
            var b = s.Bars[i];
            if (b.Close > s.Sma(i, 5)) { d.Exits.Add(s.Id); continue; }
            if (!on || b.Close <= s.Sma(i, 200) || s.Sma(i, 50) <= s.Sma(i, 200)) continue;
            var rsi = s.Rsi(i, 2);
            var atr = s.Atr(i);
            if (rsi >= 10 || atr <= 0) continue;
            d.Entries.Add(new(s.Id, s.Symbol, "trend_pullback", SignalSides.Buy, Time(date),
                b.Close, b.Close - 3m * atr, null, 100 - rsi, PaperEntry.NextOpen, 10));
        }
        return d;
    }

    /// <summary>First session of each month: hold the strongest 12-1 month names; drop a holding once outside the top 20.</summary>
    private static PaperDecision Rotation(PaperUniverse u, DateOnly date)
    {
        var d = PaperDecision.Empty;
        var at = u.Dates.BinarySearch(date);
        if (at < 1 || u.Dates[at - 1].Month == date.Month) return d;
        if (!u.RiskOn(date))
        {
            foreach (var s in u.Stocks) d.Exits.Add(s.Id);
            return d;
        }
        var ranked = At(u, date, 252).Where(x => x.S.Bars[x.I].Close > x.S.Sma(x.I, 200))
            .Select(x => (x.S, x.I, M: x.S.Bars[x.I - 21].Close / x.S.Bars[x.I - 252].Close - 1))
            .OrderByDescending(x => x.M).ToList();
        var keep = ranked.Take(20).Select(x => x.S.Id).ToHashSet();
        foreach (var s in u.Stocks)
            if (!keep.Contains(s.Id)) d.Exits.Add(s.Id);
        foreach (var (s, i, m) in ranked.Take(16))
            d.Entries.Add(new(s.Id, s.Symbol, "momentum_rotation", SignalSides.Buy, Time(date),
                s.Bars[i].Close, s.Bars[i].Close * 0.75m, null, m, PaperEntry.NextOpen, 100_000));
        return d;
    }
}

public static class PaperBacktester
{
    public static PaperState Run(
        PaperUniverse u, DateOnly from, DateOnly to, PaperConfig cfg, Func<DateOnly, PaperDecision> decide)
    {
        var s = new PaperState { Cash = cfg.Capital };
        foreach (var d in u.Dates.Where(d => d >= from && d <= to))
        {
            var r = decide(d);
            PaperEngine.Step(s, cfg, d.ToDateTime(TimeOnly.MinValue), u.BarsOn(d), r.Entries, r.Exits);
        }
        return s;
    }
}
