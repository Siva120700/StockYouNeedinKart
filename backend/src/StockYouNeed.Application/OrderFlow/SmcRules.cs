using StockYouNeed.Application.Paper;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.OrderFlow;

/// <summary>A bullish event. Level is null for a sweep, which is entered at the market next session.</summary>
public sealed record SmcEvent(string Strategy, int Index, decimal? Level, decimal Stop);

/// <summary>
/// Mechanical smart-money setups on completed daily bars. Same definitions as tools/PaperBacktest/results/smc.py.
/// Shorts use the identical code on a mirrored series.
/// </summary>
public static class SmcRules
{
    public const int Pivot = 3;
    public const int Lookback = 10;
    /// <summary>Sessions a retest level stays valid.</summary>
    public const int Valid = 10;
    public const decimal TargetR = 2m;

    public const string Sweep = "smc_sweep";
    public const string OrderBlock = "smc_order_block";
    public const string BosFvg = "smc_bos_fvg";
    public const string ChochFvg = "smc_choch_fvg";
    public const string Full = "smc_full";

    public static List<SmcEvent> Events(IReadOnlyList<(decimal O, decimal H, decimal L, decimal C)> b)
    {
        var ev = new List<SmcEvent>();
        decimal? swingHigh = null, swingLow = null;
        var state = 0;
        var lastSweep = int.MinValue / 2;
        var sweepLow = 0m;
        for (var i = 2 * Pivot; i < b.Count; i++)
        {
            // A pivot is only known once Pivot later bars have closed.
            var p = i - Pivot;
            decimal max = decimal.MinValue, min = decimal.MaxValue;
            for (var k = p - Pivot; k <= i; k++)
            {
                max = Math.Max(max, b[k].H);
                min = Math.Min(min, b[k].L);
            }
            if (b[p].H == max) swingHigh = b[p].H;
            if (b[p].L == min) swingLow = b[p].L;

            if (swingLow is decimal sl && b[i].L < sl)
            {
                if (b[i].C > sl)
                {
                    ev.Add(new(Sweep, i, null, b[i].L));
                    lastSweep = i;
                    sweepLow = b[i].L;
                }
                else state = -1;
                swingLow = null;
            }

            if (swingHigh is not decimal sh || b[i].C <= sh) continue;
            var choch = state == -1;
            state = 1;
            swingHigh = null;
            var a = Math.Max(0, i - Lookback);
            if (!choch)
                for (var q = i - 1; q > a; q--)
                    if (b[q].C < b[q].O)
                    {
                        ev.Add(new(OrderBlock, i, b[q].H, b[q].L));
                        break;
                    }
            for (var q = i; q > a + 2; q--)
            {
                if (b[q].L <= b[q - 2].H) continue;
                ev.Add(new(choch ? ChochFvg : BosFvg, i, b[q].L, b[q - 2].L));
                if (i - lastSweep <= Lookback && sweepLow < b[q].L) ev.Add(new(Full, i, b[q].L, sweepLow));
                break;
            }
        }
        return ev;
    }

    /// <summary>
    /// Setups alive after the close of <paramref name="date"/>, in the top two (buy) or bottom two (sell) sectors,
    /// whose stop is already within the 2% limit. The limit is checked again on the real futures fill.
    /// </summary>
    public static List<FlowSetup> Setups(PaperUniverse u, DateOnly date, IReadOnlyDictionary<Guid, string> sectorOf)
    {
        var (score, buy, sell) = FlowRules.Extremes(FlowRules.SectorScores(u, date, sectorOf));
        var result = new List<FlowSetup>();
        foreach (var s in u.Stocks)
        {
            var last = s.IndexOf(date);
            if (last < 60 || !sectorOf.TryGetValue(s.Id, out var sec)) continue;
            var up = buy.Contains(sec);
            if (!up && !sell.Contains(sec)) continue;
            var bars = s.Bars.Take(last + 1).ToList();
            // Reflecting prices keeps every distance equal, so a short is a long on the mirror.
            var m = up ? 0m : 2 * bars.Max(x => x.High);
            var b = bars.Select(x => up ? (x.Open, x.High, x.Low, x.Close)
                : (m - x.Open, m - x.Low, m - x.High, m - x.Close)).ToList();
            decimal Real(decimal v) => up ? v : m - v;
            var side = up ? SignalSides.Buy : SignalSides.Sell;
            foreach (var g in Events(b).GroupBy(e => e.Strategy))
            {
                var e = g.Last();
                if (e.Level is null ? e.Index != last : last - e.Index >= Valid) continue;
                if (e.Level is decimal lv)
                {
                    var touched = false;
                    for (var k = e.Index + 1; k <= last; k++) touched |= b[k].Item3 <= lv;
                    if (touched) continue;
                }
                var level = Real(e.Level ?? b[last].Item4);
                var stop = Real(e.Stop);
                if (!TradeRules.Allows(side, level, stop)) continue;
                result.Add(new(s.Id, s.Symbol, side, sec, score[sec], level, stop, 0, e.Strategy,
                    e.Level is null ? FlowEntry.Open : FlowEntry.Retest));
            }
        }
        return result;
    }
}

/// <summary>Intraday life of one SMC setup. Touching the zone only arms it; the entry is the reclaim.</summary>
public sealed class SmcTracker(FlowSetup setup)
{
    private bool _touched;
    private bool _outside;
    public FlowSetup Setup { get; } = setup;

    public enum Step { Wait, Enter, Drop }

    public Step Next(decimal spot, TimeOnly ist, bool windowReady)
    {
        var d = Setup.Side == SignalSides.Buy ? 1 : -1;
        if ((spot - Setup.Stop) * d <= 0 || ist >= new TimeOnly(15, 0)) return Step.Drop;
        if (Setup.Entry == FlowEntry.Open)
            // Entered at the first minute order flow can be judged; later than 10:00 it is a different trade.
            return ist >= new TimeOnly(10, 0) ? Step.Drop : windowReady ? Step.Enter : Step.Wait;
        if ((spot - Setup.Level) * d <= 0)
        {
            _touched = true;
            _outside = false;
            return Step.Wait;
        }
        if (!_touched || _outside) return Step.Wait;
        if (windowReady) return Step.Enter;
        // A reclaim that cannot be judged is missed; a fresh touch and reclaim may still qualify.
        _outside = true;
        return Step.Wait;
    }
}
