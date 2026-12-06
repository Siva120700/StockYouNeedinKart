using StockYouNeed.Application.OrderFlow;
using StockYouNeed.Application.Paper;
using StockYouNeed.Application.Services;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.Crypto;

/// <summary>One Binance candle. Times are Unix milliseconds (UTC). TakerBuy is the base volume bought at the ask.</summary>
public sealed record Candle(long OpenMs, long CloseMs, decimal Open, decimal High, decimal Low, decimal Close, decimal Volume, decimal TakerBuy);

public enum CryptoEntry { Cross, Retest, Open }

/// <summary>A level to watch for one UTC day. Stop is the strategy's own (structural) stop before tightening.</summary>
public sealed record CryptoSetup(string Symbol, string Side, string Strategy, decimal Level, decimal Stop, decimal MovePct, CryptoEntry Entry);

/// <summary>Futures order flow over the last 15 minutes. There are no sectors in crypto, so that check is dropped.</summary>
public sealed record CryptoFlow(bool? OiOk, bool? AggressionOk, bool? VolumeOk, decimal? BuyShare)
{
    /// <summary>Rising OI in the trade's direction is required, plus aggression or volume. Null = data cannot decide.</summary>
    public bool? Passed
    {
        get
        {
            if (OiOk is not bool oi) return null;
            if (!oi) return false;
            if (AggressionOk is true || VolumeOk is true) return true;
            return AggressionOk is false && VolumeOk is false ? false : null;
        }
    }
}

/// <summary>
/// The stock strategies carried over to Binance USDT perpetuals, paper only. Days are UTC days (05:30 IST).
/// Every trade's stop is the tighter of the strategy's own stop and 1% ("minimal stop").
/// </summary>
public static class CryptoRules
{
    public const int Version = 1;
    public const string FreshCross = "crypto_fresh_cross";
    public const string Smc = "crypto_smc";
    public const string Cross15m = "crypto_cross_15m";
    public const string FreshRetest = "crypto_fresh_retest";
    public const string Cross15mRetest = "crypto_cross_15m_retest";
    public static readonly string[] Strategies = [FreshCross, Smc, Cross15m, FreshRetest, Cross15mRetest];
    /// <summary>Price within this much of the level counts as a retest touch.</summary>
    public const decimal RetestTouchPct = 0.1m;
    /// <summary>A retest stop sits past the retest's extreme, kept between these distances from the entry.</summary>
    public const decimal RetestMinStopPct = 0.3m;
    /// <summary>A setup that pulls back more than this through the level is a failed breakout, not a retest.</summary>
    public const decimal RetestFailPct = 1m;
    public const int RetestHours = 24;
    public static readonly int[] Leverages = [2, 5];

    /// <summary>Fixed list of large, well-known coins (Binance USDT perpetuals), chosen by the user.</summary>
    public static readonly List<string> CoinList = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "XRPUSDT", "BNBUSDT", "DOGEUSDT", "ADAUSDT", "LINKUSDT", "AVAXUSDT", "LTCUSDT"];
    public const decimal Capital = 100_000m;
    /// <summary>Margin put up per trade, as a share of equity: at most five trades at once.</summary>
    public const decimal MarginPerTradePct = 20m;
    /// <summary>Most one trade may lose at its stop, as a share of equity. Shrinks the trade when the stop is wide.</summary>
    public const decimal MaxRiskPct = 2m;
    public const decimal MaxStopPct = 1m;
    /// <summary>SMC setups whose structural stop is wider than this are skipped, as for stocks.</summary>
    public const decimal SmcMaxStructuralPct = 2m;
    /// <summary>Binance taker fee 0.05% each way. The spread is paid through bid/ask fills.</summary>
    public const decimal ChargesPct = 0.10m;
    public const decimal AggressionShare = 0.60m;
    public const decimal VolumeMultiple = 1.5m;
    /// <summary>A gap-free sweep entry is only taken in the first hours of the UTC day.</summary>
    public const int OpenEntryHours = 4;

    public static bool NeedsFlow(string strategy) => strategy is not (FreshCross or FreshRetest);

    /// <summary>The retest strategy that follows a parent's breakout, if any.</summary>
    public static string? RetestOf(string strategy) => strategy switch { FreshCross => FreshRetest, Cross15m => Cross15mRetest, _ => null };

    public static int HoldDays(string strategy) => strategy is Cross15m or Cross15mRetest ? HourlyRules.HoldDays : FlowRules.MaxHoldDays;

    private static List<MarketBarRow> NewestFirst(IReadOnlyList<Candle> d, int last, int n) =>
        Enumerable.Range(0, Math.Min(n, last + 1)).Select(k => d[last - k])
            .Select(c => new MarketBarRow { Open = c.Open, High = c.High, Low = c.Low, Close = c.Close }).ToList();

    private static decimal Move(IReadOnlyList<Candle> d, int last, bool up)
    {
        var r = NewestFirst(d, last, 6);
        return (BreakoutSignalEvaluator.AvgDirectionalMovePct(r, 3, up) + BreakoutSignalEvaluator.AvgDirectionalMovePct(r, 4, up)
                + BreakoutSignalEvaluator.AvgDirectionalMovePct(r, 5, up)) / 3m;
    }

    /// <summary>
    /// Fresh two-day setups from closed daily candles, both sides (no sector ranking in crypto). The fresh cross keeps
    /// the two-day close as stop.
    /// </summary>
    public static List<CryptoSetup> CrossSetups(string symbol, IReadOnlyList<Candle> daily) => TwoBarSetups(symbol, daily, FreshCross);

    /// <summary>
    /// The same two-bar rule on closed one-hour candles: the last two hours' high/low is the level for the next hour,
    /// entered on a 15-minute close beyond it. Stop is the two-hour body. Rebuilt every hour.
    /// </summary>
    public static List<CryptoSetup> HourSetups(string symbol, IReadOnlyList<Candle> hourly) => TwoBarSetups(symbol, hourly, Cross15m);

    private static List<CryptoSetup> TwoBarSetups(string symbol, IReadOnlyList<Candle> bars, string strategy)
    {
        var res = new List<CryptoSetup>();
        var i = bars.Count - 1;
        if (i < 6) return res;
        Candle b0 = bars[i], b1 = bars[i - 1], b2 = bars[i - 2];
        foreach (var up in new[] { true, false })
        {
            if (up ? b0.High > Math.Max(b1.High, b2.High) : b0.Low < Math.Min(b1.Low, b2.Low)) continue;
            var level = up ? Math.Max(b0.High, b1.High) : Math.Min(b0.Low, b1.Low);
            var move = Move(bars, i, up);
            if (move <= 0) continue;
            var side = up ? SignalSides.Buy : SignalSides.Sell;
            if (strategy == FreshCross)
            {
                var close = up ? Math.Min(b0.Close, b1.Close) : Math.Max(b0.Close, b1.Close);
                if (up ? level > close : level < close) res.Add(new(symbol, side, FreshCross, level, close, move, CryptoEntry.Cross));
            }
            else
            {
                var body = up ? new[] { b0.Open, b0.Close, b1.Open, b1.Close }.Min() : new[] { b0.Open, b0.Close, b1.Open, b1.Close }.Max();
                res.Add(new(symbol, side, Cross15m, level, body, move, CryptoEntry.Cross));
            }
        }
        return res;
    }

    /// <summary>SMC setups alive after the last closed day, both sides, same event code as stocks.</summary>
    public static List<CryptoSetup> SmcSetups(string symbol, IReadOnlyList<Candle> daily)
    {
        var res = new List<CryptoSetup>();
        var last = daily.Count - 1;
        if (last < 60) return res;
        foreach (var up in new[] { true, false })
        {
            var m = up ? 0m : 2 * daily.Max(x => x.High);
            var b = daily.Select(x => up ? (x.Open, x.High, x.Low, x.Close) : (m - x.Open, m - x.Low, m - x.High, m - x.Close)).ToList();
            decimal Real(decimal v) => up ? v : m - v;
            var side = up ? SignalSides.Buy : SignalSides.Sell;
            foreach (var g in SmcRules.Events(b).GroupBy(e => e.Strategy))
            {
                var e = g.Last();
                if (e.Level is null ? e.Index != last : last - e.Index >= SmcRules.Valid) continue;
                if (e.Level is decimal lv)
                {
                    var touched = false;
                    for (var k = e.Index + 1; k <= last; k++) touched |= b[k].Item3 <= lv;
                    if (touched) continue;
                }
                var level = Real(e.Level ?? b[last].Item4);
                var stop = Real(e.Stop);
                if (!TradeRules.Allows(side, level, stop, SmcMaxStructuralPct)) continue;
                res.Add(new(symbol, side, Smc, level, stop, 0, e.Level is null ? CryptoEntry.Open : CryptoEntry.Retest));
            }
        }
        // One setup per side is enough: the nearest level wins.
        return res.GroupBy(s => s.Side).Select(g => g.OrderBy(s => Math.Abs(s.Level - daily[last].Close)).First()).ToList();
    }

    /// <summary>Stop and target at this entry price, or null with the reason the trade is not taken. With showAnyway (scan view only), a trade failing the reward-to-risk check still returns its stop and target.</summary>
    public static (decimal Stop, decimal Target)? Plan(CryptoSetup s, decimal entry, out string? why, bool showAnyway = false)
    {
        why = null;
        var d = s.Side == SignalSides.Buy ? 1 : -1;
        var pct = entry * (1 - d * MaxStopPct / 100m);
        // Tighter of the strategy's stop and 1%, provided the strategy's stop is still on the losing side.
        var stop = (s.Stop - entry) * d < 0 && (s.Stop - pct) * d > 0 ? s.Stop : pct;
        if (s.Strategy is FreshRetest or Cross15mRetest)
        {
            // Just past the retest extreme, but never closer than 0.3% (noise) nor wider than 1%.
            var min = entry * (1 - d * RetestMinStopPct / 100m);
            if ((stop - min) * d > 0) stop = min;
        }
        var risk = (entry - stop) * d;
        if (risk <= 0) { why = "stop_beyond_entry"; return null; }
        if (s.Strategy == Smc) return (stop, entry + d * SmcRules.TargetR * risk);
        var target = s.Level * (1 + d * s.MovePct);
        if (s.Strategy is FreshCross or FreshRetest)
        {
            // The fresh cross has no reward-to-risk gate; a target already passed falls back to 2R.
            if ((target - entry) * d <= risk) target = entry + d * 2 * risk;
            return (stop, target);
        }
        if ((target - entry) * d < HourlyRules.MinRewardRisk * risk) { why = "rr_below_1.5"; return showAnyway ? (stop, target) : null; }
        return (stop, target);
    }

    /// <summary>Rupee exposure: 20% of equity as margin times leverage, cut so the loss at the stop stays within 2%.</summary>
    public static decimal Notional(decimal equity, decimal marginUsed, int leverage, decimal entry, decimal stop)
    {
        if (equity <= 0 || entry <= 0) return 0;
        var margin = Math.Min(equity * MarginPerTradePct / 100m, equity - marginUsed);
        if (margin <= 0) return 0;
        var stopPct = Math.Abs(entry - stop) / entry * 100m + ChargesPct;
        return Math.Round(Math.Min(margin * leverage, equity * MaxRiskPct / stopPct), 2);
    }

    public static decimal NetPct(string side, decimal entry, decimal exit) =>
        (side == SignalSides.Buy ? exit / entry - 1 : 1 - exit / entry) * 100m - ChargesPct;

    public static decimal Pnl(string side, decimal entry, decimal exit, decimal notional) =>
        Math.Round(notional * NetPct(side, entry, exit) / 100m, 2);

    /// <summary>Price at which the exchange would liquidate (maintenance margin about 0.5%).</summary>
    public static decimal Liquidation(string side, decimal entry, int leverage) =>
        entry * (1 + (side == SignalSides.Buy ? -1 : 1) * (1m / leverage - 0.005m));

    /// <summary>Order flow over the last 15 closed one-minute candles, 5-minute OI, and the day's 15-minute volume.</summary>
    public static CryptoFlow Flow(string side, IReadOnlyList<Candle> minutes, IReadOnlyList<decimal> oi, IReadOnlyList<Candle> quarters)
    {
        var w = minutes.TakeLast(15).ToList();
        if (w.Count < 15) return new(null, null, null, null);
        var vol = w.Sum(x => x.Volume);
        decimal? share = vol > 0 ? w.Sum(x => x.TakerBuy) / vol : null;
        bool? agg = share is decimal s ? (side == SignalSides.Buy ? s : 1 - s) >= AggressionShare : null;
        bool? oiOk = oi.Count >= 2 && oi[0] > 0
            ? FuturesBuildUp.Classify(w[^1].Close, w[0].Open, (long)(oi[^1] * 1000), (long)(oi[0] * 1000), null) == (side == SignalSides.Buy ? "long_buildup" : "short_buildup")
            : null;
        var normal = quarters.Count >= 20 ? quarters.Average(q => q.Volume) : 0;
        bool? volOk = normal > 0 ? vol >= normal * VolumeMultiple : null;
        return new(oiOk, agg, volOk, share);
    }

    /// <summary>True when the last closed candle is the first one given (the level's hour so far) to close beyond the level.</summary>
    public static bool FirstCloseBeyond(CryptoSetup s, IReadOnlyList<Candle> todayClosed)
    {
        if (todayClosed.Count == 0) return false;
        var d = s.Side == SignalSides.Buy ? 1 : -1;
        bool Beyond(Candle c) => (c.Close - s.Level) * d > 0;
        return Beyond(todayClosed[^1]) && !todayClosed.Take(todayClosed.Count - 1).Any(Beyond);
    }
}

/// <summary>Retest SMC setup: touching the zone arms it, reclaiming it enters (same as stocks, without session cut-offs).</summary>
public sealed class CryptoSmcTracker(CryptoSetup setup, DateTimeOffset dayStart)
{
    private bool _touched;
    public CryptoSetup Setup { get; } = setup;
    public bool Done { get; private set; }

    public bool Next(decimal price, DateTimeOffset now)
    {
        if (Done) return false;
        var d = Setup.Side == SignalSides.Buy ? 1 : -1;
        if ((price - Setup.Stop) * d <= 0) { Done = true; return false; }
        if (Setup.Entry == CryptoEntry.Open)
        {
            Done = true;
            return now < dayStart.AddHours(CryptoRules.OpenEntryHours);
        }
        if ((price - Setup.Level) * d <= 0) { _touched = true; return false; }
        if (!_touched) return false;
        Done = true;
        return true;
    }
}

/// <summary>
/// After a breakout (the parent strategy's trigger), waits for price to come back to the level and close beyond it
/// again: on a one-minute close for the fresh cross, on a 15-minute close for the 15-minute cross. Feed only candles
/// that open after the breakout.
/// </summary>
public sealed class CryptoRetestTracker(CryptoSetup parent, long armedMs)
{
    private bool _touched;
    private decimal _extreme;
    public CryptoSetup Parent { get; } = parent;
    public long ArmedMs { get; } = armedMs;
    public string Strategy { get; } = CryptoRules.RetestOf(parent.Strategy)!;
    public bool Quarter => Strategy == CryptoRules.Cross15mRetest;
    public bool Done { get; private set; }

    /// <summary>The setup to enter with (stop at the retest extreme), or null to keep waiting.</summary>
    public CryptoSetup? Feed(Candle b)
    {
        if (Done || b.OpenMs < ArmedMs) return null;
        if (b.OpenMs >= ArmedMs + CryptoRules.RetestHours * 3_600_000L) { Done = true; return null; }
        var buy = Parent.Side == SignalSides.Buy;
        var d = buy ? 1 : -1;
        var level = Parent.Level;
        var far = buy ? b.Low : b.High;
        if ((far - level * (1 - d * CryptoRules.RetestFailPct / 100m)) * d < 0) { Done = true; return null; }
        if ((far - level * (1 + d * CryptoRules.RetestTouchPct / 100m)) * d <= 0)
        {
            _extreme = _touched ? (buy ? Math.Min(_extreme, far) : Math.Max(_extreme, far)) : far;
            _touched = true;
        }
        if (!_touched || (b.Close - level) * d <= 0) return null;
        Done = true;
        return Parent with { Strategy = Strategy, Stop = _extreme * (1 - d * 0.0005m) };
    }
}
