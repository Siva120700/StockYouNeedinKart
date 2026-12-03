using StockYouNeed.Domain;

namespace StockYouNeed.Application.Paper;

/// <summary>System-wide entry rule: no trade whose stop is more than 2% from entry.</summary>
public static class TradeRules
{
    public const decimal MaxStopPct = 2m;

    /// <summary>Distance to the stop in percent; negative once the stop is in profit.</summary>
    public static decimal StopPct(string side, decimal entry, decimal stop) =>
        entry <= 0 ? decimal.MaxValue : (side == SignalSides.Buy ? entry - stop : stop - entry) / entry * 100m;

    public static bool Allows(string side, decimal entry, decimal stop, decimal maxPct = MaxStopPct) =>
        StopPct(side, entry, stop) is var p && p > 0 && p <= maxPct;

    public static void EnsureEntry(string side, decimal entry, decimal stop)
    {
        if (!Allows(side, entry, stop))
            throw new InvalidOperationException(
                $"Trade blocked: stop loss is {StopPct(side, entry, stop):0.##}% from entry; it must be above 0% and at most {MaxStopPct:0.##}%.");
    }

    /// <summary>An open position's stop may always be tightened, but never widened past the limit.</summary>
    public static void EnsureStopUpdate(string side, decimal entry, decimal oldStop, decimal newStop)
    {
        var p = StopPct(side, entry, newStop);
        if (p > MaxStopPct && p > StopPct(side, entry, oldStop))
            throw new InvalidOperationException(
                $"Stop update blocked: {p:0.##}% from entry is wider than the {MaxStopPct:0.##}% limit.");
    }
}
