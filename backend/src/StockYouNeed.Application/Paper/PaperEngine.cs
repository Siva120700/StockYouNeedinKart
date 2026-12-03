using StockYouNeed.Domain;

namespace StockYouNeed.Application.Paper;

public sealed record PaperBar(DateTime Time, decimal Open, decimal High, decimal Low, decimal Close, long Volume);

public enum PaperEntry { NextOpen, Limit, Stop }

/// <summary>A decision made at a bar's close. It can only fill on a later bar.</summary>
public sealed record PaperSignal(
    Guid InstrumentId, string Symbol, string Strategy, string Side, DateTime Time,
    decimal Entry, decimal Stop, decimal? Target, decimal Score = 0,
    PaperEntry Mode = PaperEntry.NextOpen, int MaxBars = 20, decimal? TrailDistance = null);

/// <summary>Cash-delivery charges; rates are assumptions, check them against the broker's current sheet.</summary>
public sealed class PaperConfig
{
    public decimal Capital { get; set; } = 300_000m;
    public decimal RiskPct { get; set; } = 1m;
    public int MaxPositions { get; set; } = 6;
    public decimal MaxAllocPct { get; set; } = 20m;
    public decimal MaxOpenRiskPct { get; set; } = 5m;
    /// <summary>Skip, never tighten: applies to the planned entry and to the actual fill.</summary>
    public decimal MaxStopPct { get; set; } = TradeRules.MaxStopPct;
    public decimal SlippageBps { get; set; } = 5m;
    public bool ChargeCosts { get; set; } = true;
    /// <summary>Research only: a cash account cannot hold a short overnight.</summary>
    public bool AllowShort { get; set; }

    public decimal Charges(decimal value, bool isSell)
    {
        if (!ChargeCosts || value <= 0) return 0;
        var brokerage = Math.Max(5m, Math.Min(20m, value * 0.001m));
        var exchange = value * 0.0000297m + value * 0.000001m;
        var total = brokerage + exchange + (brokerage + exchange) * 0.18m + value * 0.001m; // GST, STT
        return Math.Round(total + (isSell ? 23.6m : value * 0.00015m), 2); // DP charge / stamp duty
    }

    /// <summary>Bought and sold the same day: STT on the sell side only, lower stamp duty, no DP charge.</summary>
    public decimal IntradayCharges(decimal value, bool isSell)
    {
        if (!ChargeCosts || value <= 0) return 0;
        var fees = Math.Max(5m, Math.Min(20m, value * 0.001m)) + value * 0.0000307m;
        return Math.Round(fees * 1.18m + value * (isSell ? 0.00025m : 0.00003m), 2);
    }
}

public sealed class PaperPosition
{
    public Guid InstrumentId { get; set; }
    public string Symbol { get; set; } = "";
    public string Strategy { get; set; } = "";
    public string Side { get; set; } = SignalSides.Buy;
    public DateTime EntryTime { get; set; }
    public decimal EntryPrice { get; set; }
    public int Quantity { get; set; }
    public decimal InitialStop { get; set; }
    public decimal Stop { get; set; }
    public decimal? Target { get; set; }
    public decimal? TrailDistance { get; set; }
    public decimal LastPrice { get; set; }
    public decimal EntryCharges { get; set; }
    public int BarsHeld { get; set; }
    public int MaxBars { get; set; }
    public bool ExitNextOpen { get; set; }
    public int Direction => Side == SignalSides.Buy ? 1 : -1;
    public decimal Unrealized => (LastPrice - EntryPrice) * Quantity * Direction;
    public decimal OpenRisk => Math.Max(0, (EntryPrice - Stop) * Direction) * Quantity;
}

public sealed record PaperTrade(
    string Symbol, string Strategy, string Side, DateTime EntryTime, decimal EntryPrice, int Quantity,
    decimal InitialStop, DateTime ExitTime, decimal ExitPrice, string Reason,
    decimal Charges, decimal NetPnl, decimal RMultiple);

public sealed record PaperEquityPoint(DateTime Time, decimal Equity);

/// <summary>Complete, serialisable wallet. Backtest and live wallet both advance it through PaperEngine.Step.</summary>
public sealed class PaperState
{
    public decimal Cash { get; set; }
    public DateTime? LastTime { get; set; }
    public List<PaperPosition> Positions { get; set; } = [];
    public List<PaperSignal> Pending { get; set; } = [];
    public List<PaperTrade> Trades { get; set; } = [];
    public List<PaperEquityPoint> Equity { get; set; } = [];
    public decimal CurrentEquity => Cash + Positions.Sum(Value);
    /// <summary>Cash was debited by entry notional for both directions.</summary>
    internal static decimal Value(PaperPosition p) => p.EntryPrice * p.Quantity + p.Unrealized;
}

public static class PaperEngine
{
    /// <summary>
    /// Advance one bar. Order: exits due at the open, entries, then intrabar stop/target (stop wins ties), then
    /// time stop and trailing at the close. <paramref name="signals"/> were computed from this bar's close and
    /// become pending for the next bar.
    /// </summary>
    public static void Step(
        PaperState s, PaperConfig cfg, DateTime time, IReadOnlyDictionary<Guid, PaperBar> bars,
        IEnumerable<PaperSignal> signals, IReadOnlySet<Guid>? exitNextOpen = null)
    {
        if (s.LastTime is DateTime last && time <= last)
            throw new InvalidOperationException($"Bar {time:u} is not after {last:u}.");

        foreach (var p in s.Positions.ToList())
        {
            if (!bars.TryGetValue(p.InstrumentId, out var b)) continue;
            var d = p.Direction;
            if (p.ExitNextOpen) Close(s, cfg, p, time, b.Open, "signal", true);
            else if ((b.Open - p.Stop) * d <= 0) Close(s, cfg, p, time, b.Open, "gap_stop", true);
            else if (p.Target is decimal t && (b.Open - t) * d >= 0) Close(s, cfg, p, time, b.Open, "target", false);
        }

        var openFills = new HashSet<PaperPosition>(s.Positions);
        var equity = s.CurrentEquity;
        foreach (var o in s.Pending.OrderByDescending(x => x.Score).ThenBy(x => x.InstrumentId))
        {
            if (!cfg.AllowShort && o.Side != SignalSides.Buy) continue;
            if (s.Positions.Count >= cfg.MaxPositions) break;
            if (s.Positions.Any(p => p.InstrumentId == o.InstrumentId)) continue;
            if (!bars.TryGetValue(o.InstrumentId, out var b)) continue;
            var d = o.Side == SignalSides.Buy ? 1 : -1;
            decimal raw;
            switch (o.Mode)
            {
                case PaperEntry.Limit:
                    if ((d > 0 ? b.Low : -b.High) > o.Entry * d) continue;
                    raw = d > 0 ? Math.Min(b.Open, o.Entry) : Math.Max(b.Open, o.Entry);
                    break;
                case PaperEntry.Stop:
                    if ((d > 0 ? b.High : -b.Low) < o.Entry * d) continue;
                    raw = d > 0 ? Math.Max(b.Open, o.Entry) : Math.Min(b.Open, o.Entry);
                    break;
                default: raw = b.Open; break;
            }
            var price = raw * (1 + d * (o.Mode == PaperEntry.Limit ? 0 : cfg.SlippageBps) / 10_000m);
            var risk = (price - o.Stop) * d;
            if (!TradeRules.Allows(o.Side, o.Entry, o.Stop, cfg.MaxStopPct)
                || !TradeRules.Allows(o.Side, price, o.Stop, cfg.MaxStopPct)) continue;
            if (risk <= 0 || (o.Target is decimal t && (t - price) * d <= 0)) continue;

            var riskRoom = Math.Min(equity * cfg.RiskPct / 100m,
                equity * cfg.MaxOpenRiskPct / 100m - s.Positions.Sum(p => p.OpenRisk));
            var qty = (int)Math.Floor(Math.Min(riskRoom / risk,
                Math.Min(equity * cfg.MaxAllocPct / 100m, s.Cash * 0.995m) / price));
            if (qty < 1) continue;
            var charges = cfg.Charges(price * qty, d < 0);
            if (price * qty + charges > s.Cash) continue;
            s.Cash -= price * qty + charges;
            var pos = new PaperPosition
            {
                InstrumentId = o.InstrumentId, Symbol = o.Symbol, Strategy = o.Strategy, Side = o.Side,
                EntryTime = time, EntryPrice = price, Quantity = qty, InitialStop = o.Stop, Stop = o.Stop,
                Target = o.Target, TrailDistance = o.TrailDistance, LastPrice = price,
                EntryCharges = charges, MaxBars = o.MaxBars
            };
            s.Positions.Add(pos);
            if (o.Mode == PaperEntry.NextOpen) openFills.Add(pos);
        }

        foreach (var p in s.Positions.ToList())
        {
            if (!bars.TryGetValue(p.InstrumentId, out var b)) continue;
            var d = p.Direction;
            p.BarsHeld++;
            if ((d > 0 ? b.Low - p.Stop : p.Stop - b.High) <= 0) { Close(s, cfg, p, time, p.Stop, "stop", true); continue; }
            // Filled mid-bar: the favourable extreme may predate the fill, so no target credit on this bar.
            if (openFills.Contains(p) && p.Target is decimal t && (d > 0 ? b.High - t : t - b.Low) >= 0)
            { Close(s, cfg, p, time, t, "target", false); continue; }
            p.LastPrice = b.Close;
            if (p.BarsHeld >= p.MaxBars) { Close(s, cfg, p, time, b.Close, "time_stop", true); continue; }
            if (p.TrailDistance is decimal td)
                p.Stop = d > 0 ? Math.Max(p.Stop, b.Close - td) : Math.Min(p.Stop, b.Close + td);
            if (exitNextOpen?.Contains(p.InstrumentId) == true) p.ExitNextOpen = true;
        }

        s.Pending = signals.ToList();
        s.LastTime = time;
        s.Equity.Add(new PaperEquityPoint(time, Math.Round(s.CurrentEquity, 2)));
    }

    private static void Close(PaperState s, PaperConfig cfg, PaperPosition p, DateTime time, decimal raw, string reason, bool slip)
    {
        var d = p.Direction;
        var price = raw * (1 - (slip ? d * cfg.SlippageBps / 10_000m : 0));
        var charges = cfg.Charges(price * p.Quantity, d > 0);
        if (p.EntryTime.Date == time.Date)
        {
            // Entry was provisionally charged at delivery rates; settle the round trip as intraday.
            var entry = cfg.IntradayCharges(p.EntryPrice * p.Quantity, d < 0);
            s.Cash += p.EntryCharges - entry;
            p.EntryCharges = entry;
            charges = cfg.IntradayCharges(price * p.Quantity, d > 0);
        }
        var gross = (price - p.EntryPrice) * p.Quantity * d;
        s.Cash += p.EntryPrice * p.Quantity + gross - charges;
        s.Positions.Remove(p);
        var net = gross - charges - p.EntryCharges;
        var risk = Math.Abs(p.EntryPrice - p.InitialStop) * p.Quantity;
        s.Trades.Add(new PaperTrade(p.Symbol, p.Strategy, p.Side, p.EntryTime, Math.Round(p.EntryPrice, 2), p.Quantity,
            p.InitialStop, time, Math.Round(price, 2), reason, charges + p.EntryCharges, Math.Round(net, 2),
            risk > 0 ? Math.Round(net / risk, 3) : 0));
    }
}

public sealed record PaperStats(
    decimal FinalEquity, decimal ReturnPct, decimal CagrPct, decimal MaxDrawdownPct, int Trades, decimal WinRatePct,
    decimal ProfitFactor, decimal AvgR, decimal AvgRCiLow, decimal AvgRCiHigh, decimal Charges)
{
    /// <summary>Open positions are marked to market in equity; trade statistics cover closed trades only.</summary>
    public static PaperStats From(PaperState s, decimal capital)
    {
        decimal peak = capital, dd = 0;
        foreach (var e in s.Equity)
        {
            peak = Math.Max(peak, e.Equity);
            dd = Math.Max(dd, (peak - e.Equity) / peak * 100);
        }
        var final = s.Equity.Count > 0 ? s.Equity[^1].Equity : capital;
        var years = s.Equity.Count > 1 ? (s.Equity[^1].Time - s.Equity[0].Time).TotalDays / 365.25 : 0;
        var cagr = years > 0.05 && final > 0 ? (Math.Pow((double)(final / capital), 1 / years) - 1) * 100 : 0;
        var wins = s.Trades.Where(t => t.NetPnl > 0).Sum(t => t.NetPnl);
        var losses = -s.Trades.Where(t => t.NetPnl <= 0).Sum(t => t.NetPnl);
        var n = s.Trades.Count;
        var r = s.Trades.Select(t => (double)t.RMultiple).ToList();
        var mean = n > 0 ? r.Average() : 0;
        var half = n > 1 ? 1.96 * Math.Sqrt(r.Sum(x => (x - mean) * (x - mean)) / (n - 1) / n) : 0;
        decimal D(double v) => Math.Round((decimal)v, 3);
        return new(final, Math.Round((final / capital - 1) * 100, 2), Math.Round((decimal)cagr, 2), Math.Round(dd, 2), n,
            n > 0 ? Math.Round(100m * s.Trades.Count(t => t.NetPnl > 0) / n, 1) : 0,
            losses > 0 ? Math.Round(wins / losses, 2) : 0, D(mean), D(mean - half), D(mean + half),
            Math.Round(s.Trades.Sum(t => t.Charges), 0));
    }
}
