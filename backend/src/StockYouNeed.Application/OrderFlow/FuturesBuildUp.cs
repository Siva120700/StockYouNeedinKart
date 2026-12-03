using StockYouNeed.Domain;

namespace StockYouNeed.Application.OrderFlow;

/// <summary>Futures positioning from price change and OI change. The trade's side plays no part in the label.</summary>
public static class FuturesBuildUp
{
    public static string Classify(decimal? price, decimal? oldPrice, long? oi, long? oldOi, decimal? premiumPct)
    {
        if (price is not > 0 || oldPrice is not > 0 || oi is null || oldOi is null or 0)
            return premiumPct is > 0 ? "premium_positive" : premiumPct is < 0 ? "premium_negative" : "oi_unknown";
        if (price == oldPrice || oi == oldOi) return "oi_flat";
        return (price > oldPrice, oi > oldOi) switch
        {
            (true, true) => "long_buildup",
            (false, true) => "short_buildup",
            (true, false) => "short_covering",
            _ => "long_unwinding"
        };
    }

    public static bool IsConflict(string side, string? buildUp) =>
        (side == SignalSides.Buy && buildUp is "short_buildup")
        || (side == SignalSides.Sell && buildUp is "long_buildup");
}
