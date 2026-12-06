using StockYouNeed.Application.Paper;
using StockYouNeed.Application.Services;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.OrderFlow;

/// <summary>Live paper wallets, one per strategy family, each starting with Rs 3,00,000. No orders are placed.</summary>
public static class WalletRules
{
    public const decimal Capital = 300_000m;
    public const decimal MarginPct = MomentumFuturesService.StockFuturesMarginPct;
    /// <summary>Lots per trade. There is no risk-per-trade cap (the user's rule): a trade enters when its margin fits.</summary>
    public const int LotsPerTrade = 1;

    public const string Smc = "smc";
    public static readonly string[] Families = [FlowRules.FreshCross, Smc, HourlyRules.Strategy];

    public static string Family(string strategy) => strategy.StartsWith("smc_", StringComparison.Ordinal) ? Smc : strategy;

    /// <summary>No new trade is opened at or after this IST time, in any NSE strategy.</summary>
    public static readonly TimeOnly NoNewTradesFrom = new(15, 0);

    /// <summary>Fresh cross trades on the cross alone; order flow is still recorded on each of its trades.</summary>
    public static bool NeedsOrderFlow(string strategy) => Family(strategy) != FlowRules.FreshCross;

    public static int MaxHoldDays(string strategy) => Family(strategy) == HourlyRules.Strategy ? HourlyRules.HoldDays : FlowRules.MaxHoldDays;

    /// <summary>One lot when its margin fits in free equity and the stop is on the losing side; 0 = does not fit.</summary>
    public static int Lots(decimal equity, decimal marginUsed, decimal entry, decimal stop, int lotSize)
    {
        if (equity <= 0 || entry <= 0 || lotSize <= 0 || entry == stop) return 0;
        return entry * lotSize * MarginPct * LotsPerTrade <= equity - marginUsed ? LotsPerTrade : 0;
    }

    public static decimal Margin(decimal entry, int lots, int lotSize) => Math.Round(entry * lots * lotSize * MarginPct, 2);

    /// <summary>Rupee result after round-trip charges.</summary>
    public static decimal Pnl(string side, decimal entry, decimal exit, int lots, int lotSize)
    {
        var qty = (decimal)lots * lotSize;
        var gross = (side == SignalSides.Buy ? exit - entry : entry - exit) * qty;
        return Math.Round(gross - entry * qty * FlowRules.ChargesPct / 100m, 2);
    }
}

/// <summary>
/// Hourly cross (now on 15-minute candles): any sector, fresh two-day level, first 15-minute close beyond it, entry at
/// the next 15-minute candle's open; the 15-minute close beat the 1-hour close in a one-year test on 222 stocks. Then
/// stop the tighter of 1% and the two-day body, target the two-day level plus the average 3/4/5-day move,
/// only when that gives at least 1.5 reward to risk, and only when the stock's sector flow today agrees.
/// </summary>
public static class HourlyRules
{
    public const string Strategy = "hourly_cross";
    public const decimal MaxStopPct = 1m;
    public const decimal MinRewardRisk = 1.5m;
    public const int HoldDays = 5;
    /// <summary>Candle length the cross is judged on.</summary>
    public const int SlotMinutes = 15;
    /// <summary>The last entry is the open of the 15:00 candle (slot 23).</summary>
    public const int LastEntrySlot = 23;
    /// <summary>No new live-cross entries after this time.</summary>
    public static readonly TimeOnly LastEntry = new(15, 0);
    private static readonly TimeOnly Open = new(9, 15);

    /// <summary>Candle of the session: 0 = 09:15-09:30, 1 = 09:30-09:45 ... 24 = 15:15-15:30.</summary>
    public static int Slot(TimeOnly ist) => ist < Open ? -1 : (int)((ist - Open).TotalMinutes / SlotMinutes);

    public static TimeOnly SlotStart(int slot) => Open.AddMinutes(SlotMinutes * slot);

    /// <summary>Both sides for every stock that did not cross on <paramref name="date"/>. Unmapped stocks get an empty sector.</summary>
    public static List<FlowSetup> Setups(PaperUniverse u, DateOnly date, IReadOnlyDictionary<Guid, string> sectorOf)
    {
        var result = new List<FlowSetup>();
        foreach (var s in u.Stocks)
        {
            var i = s.IndexOf(date);
            if (i < 6) continue;
            MarketBarRow b0 = s.Bars[i], b1 = s.Bars[i - 1], b2 = s.Bars[i - 2];
            var sec = sectorOf.TryGetValue(s.Id, out var x) ? x : "";
            var recent = s.NewestFirst(i, 6);
            foreach (var up in new[] { true, false })
            {
                if (up ? b0.High > Math.Max(b1.High, b2.High) : b0.Low < Math.Min(b1.Low, b2.Low)) continue;
                var level = up ? Math.Max(b0.High, b1.High) : Math.Min(b0.Low, b1.Low);
                var body = up ? new[] { b0.Open, b0.Close, b1.Open, b1.Close }.Min() : new[] { b0.Open, b0.Close, b1.Open, b1.Close }.Max();
                var move = (BreakoutSignalEvaluator.AvgDirectionalMovePct(recent, 3, up)
                            + BreakoutSignalEvaluator.AvgDirectionalMovePct(recent, 4, up)
                            + BreakoutSignalEvaluator.AvgDirectionalMovePct(recent, 5, up)) / 3m;
                if (move <= 0) continue;
                result.Add(new(s.Id, s.Symbol, up ? SignalSides.Buy : SignalSides.Sell, sec, 0, level, body, move,
                    Strategy, FlowEntry.Cross));
            }
        }
        return result;
    }

    /// <summary>Stop and target in futures prices, or null when the trade misses the 1.5 reward-to-risk rule.</summary>
    public static (decimal Stop, decimal Target)? Plan(string side, decimal entry, decimal level, decimal body, decimal move, decimal basis)
    {
        var d = side == SignalSides.Buy ? 1 : -1;
        var pct = entry * (1 - d * MaxStopPct / 100m);
        var b = body + basis;
        // Tighter of the two: the one nearer to the entry, provided it is on the losing side.
        var stop = (b - entry) * d < 0 && (b - pct) * d > 0 ? b : pct;
        var target = level * (1 + d * move) + basis;
        var risk = (entry - stop) * d;
        if (risk <= 0 || (target - entry) * d < MinRewardRisk * risk) return null;
        return (stop, target);
    }

    /// <summary>True when the hour's close is beyond the level.</summary>
    public static bool ClosedBeyond(FlowSetup s, decimal close) => (close - s.Level) * (s.Side == SignalSides.Buy ? 1 : -1) > 0;

    /// <summary>Today's money flow so far, signed: price change times volume traded in each interval.</summary>
    public static decimal FlowStep(decimal prevSpot, decimal spot, long prevVolume, long volume) =>
        volume > prevVolume && prevSpot > 0 ? (spot - prevSpot) * (volume - prevVolume) : 0;

    /// <summary>Sector agrees when its combined flow today points the trade's way. Null for a stock with no sector.</summary>
    public static bool? SectorAgrees(string side, IEnumerable<decimal>? peerFlows)
    {
        if (peerFlows is null) return null;
        var sum = peerFlows.Sum();
        return side == SignalSides.Buy ? sum > 0 : sum < 0;
    }
}

/// <summary>One candle for the chart. Time is seconds since 1970 on the IST clock, so the chart shows Indian times.</summary>
public sealed record ChartBar(long Time, decimal Open, decimal High, decimal Low, decimal Close, long Volume);

public sealed record WalletDay(
    DateOnly Date, decimal Equity, decimal Cash, decimal MarginUsed, decimal RealizedToday, decimal Realized,
    decimal Unrealized, int OpenPositions, int Opened, int Closed);

public sealed record WalletPosition(
    string Strategy, string Symbol, string Side, string Sector, DateTimeOffset EntryTime, decimal Entry, decimal Stop,
    decimal Target, int Lots, int LotSize, decimal Margin, decimal? LastPrice, decimal? Unrealized, DateTimeOffset? ExitTime,
    decimal? Exit, string? ExitReason, decimal? Pnl, bool? Passed, bool? OiOk = null, bool? AggressionOk = null,
    bool? VolumeOk = null, bool? SectorOk = null, decimal? NetPct = null, int RulesVersion = 0,
    decimal Basis = 0, decimal? Spot = null)
{
    /// <summary>The equity (cash) levels the exit is judged on; Stop and Target are those plus the entry's futures premium.</summary>
    public decimal EquityStop => Stop - Basis;
    public decimal EquityTarget => Target - Basis;
    /// <summary>Rupee result of the whole position if it exits at the stop or at the target (futures price, before charges).</summary>
    public decimal PnlAtStop => (Side == SignalSides.Buy ? Stop - Entry : Entry - Stop) * Lots * LotSize;
    public decimal PnlAtTarget => (Side == SignalSides.Buy ? Target - Entry : Entry - Target) * Lots * LotSize;
}

public sealed record WalletSignals(int Total, int Passed, int Rejected, int NotJudged, int InWallet, int TooBig);

public sealed record StrategyWalletView(
    string Strategy, decimal Capital, DateOnly? Since, decimal Equity, decimal Cash, decimal MarginUsed, decimal Realized,
    decimal Unrealized, decimal ReturnPct, decimal MaxDrawdownPct, int Wins, int Losses, WalletSignals Signals,
    List<WalletDay> Days, List<WalletPosition> Open, List<WalletPosition> Closed, List<WalletPosition> Today);
