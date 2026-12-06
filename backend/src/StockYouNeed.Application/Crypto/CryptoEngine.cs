using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StockYouNeed.Application.OrderFlow;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.Crypto;

/// <summary>Binance USDT-perpetual public market data.</summary>
public interface ICryptoMarket
{
    Task<List<string>> TopSymbolsAsync(int n, CancellationToken ct);
    /// <summary>Oldest first. The last candle may still be open (CloseMs in the future).</summary>
    Task<List<Candle>> KlinesAsync(string symbol, string interval, int limit, CancellationToken ct, long? startMs = null);
    Task<Dictionary<string, (decimal Bid, decimal Ask)>> BookAsync(CancellationToken ct);
    /// <summary>Open interest every 5 minutes, oldest first.</summary>
    Task<List<decimal>> OpenInterestAsync(string symbol, int limit, CancellationToken ct);
}

public sealed record CryptoSignalRow(
    long Id, string Strategy, string Symbol, string Side, DateTimeOffset SignalTime, DateOnly UtcDay, decimal Level,
    decimal Price, decimal? Stop, decimal? Target, bool? OiOk, bool? AggressionOk, bool? VolumeOk, decimal? BuyShare,
    bool? Passed, string Verdict);

public sealed record CryptoPositionRow(
    long Id, long? SignalId, string Strategy, int Leverage, string Symbol, string Side, DateTimeOffset EntryTime,
    decimal Entry, decimal Stop, decimal Target, decimal Notional, decimal Margin, DateTimeOffset HoldUntil,
    decimal? LastPrice, DateTimeOffset? ExitTime, decimal? Exit, string? ExitReason, decimal? Pnl)
{
    public decimal? Unrealized => ExitTime is null && LastPrice is decimal p ? CryptoRules.Pnl(Side, Entry, p, Notional) : null;
}

public interface ICryptoRepository
{
    Task<IAsyncDisposable?> TryLockAsync(CancellationToken ct);
    /// <summary>Null when this strategy already signalled this coin, side and level today.</summary>
    Task<long?> TryInsertSignalAsync(CryptoSignalRow s, CancellationToken ct);
    Task UpdateVerdictAsync(long id, string verdict, CancellationToken ct);
    Task<List<CryptoPositionRow>> PositionsAsync(string? strategy, bool openOnly, CancellationToken ct);
    Task InsertPositionAsync(CryptoPositionRow p, CancellationToken ct);
    Task UpdatePositionAsync(long id, decimal last, DateTimeOffset? exitTime, decimal? exit, string? reason, decimal? pnl, CancellationToken ct);
    Task<List<CryptoSignalRow>> SignalsAsync(string strategy, int limit, CancellationToken ct);
}

public sealed record CryptoDay(DateOnly Date, decimal Equity, decimal Realized, int Opened, int Closed);

public sealed record CryptoWalletView(
    string Strategy, int Leverage, decimal Capital, decimal Equity, decimal FreeCash, decimal MarginUsed, decimal Realized,
    decimal Unrealized, decimal ReturnPct, decimal MaxDrawdownPct, int Wins, int Losses, List<CryptoDay> Days,
    List<CryptoPositionRow> Open, List<CryptoPositionRow> Closed);

public sealed record CryptoStrategyView(string Strategy, List<CryptoWalletView> Wallets, List<CryptoSignalRow> Signals, List<string> Watching);

/// <summary>
/// Runs every minute, round the clock. State that matters (signals, positions) is in the database; setups and the
/// previous minute's prices are rebuilt in memory after a restart.
/// </summary>
public sealed class CryptoEngine(IServiceProvider sp, ICryptoMarket market, ILogger<CryptoEngine> log)
{
    private DateOnly _day;
    private List<string> _coins = [];
    private List<CryptoSetup> _setups = [];
    private List<CryptoSmcTracker> _smc = [];
    private List<CryptoRetestTracker> _retests = [];
    private Dictionary<string, decimal> _prev = [];
    private long _lastQuarter;
    /// <summary>Hourly setups for the 15-minute strategies, and the start of the hour they apply to (Unix ms).</summary>
    private List<CryptoSetup> _hourSetups = [];
    private long _hourMs;
    public IReadOnlyList<string> Coins => _coins;

    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    private static DateTimeOffset DayStart(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    public async Task TickAsync(CancellationToken ct)
    {
        var now = Clock();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (today != _day || _coins.Count == 0) await PrepareAsync(today, ct);

        await using var scope = sp.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<ICryptoRepository>();
        var book = await market.BookAsync(ct);
        var mid = book.Where(b => b.Value.Bid > 0 && b.Value.Ask > 0).ToDictionary(b => b.Key, b => (b.Value.Bid + b.Value.Ask) / 2);

        await ManageExitsAsync(repo, book, now, ct);

        var fired = new List<CryptoSetup>();
        foreach (var s in _setups.Where(s => s.Strategy == CryptoRules.FreshCross))
            if (mid.TryGetValue(s.Symbol, out var p) && _prev.TryGetValue(s.Symbol, out var q))
            {
                var d = s.Side == SignalSides.Buy ? 1 : -1;
                if ((p - s.Level) * d > 0 && (q - s.Level) * d <= 0) fired.Add(s);
            }
        foreach (var t in _smc)
            if (mid.TryGetValue(t.Setup.Symbol, out var p) && t.Next(p, now)) fired.Add(t.Setup);

        // First tick after each 15-minute boundary judges the candle that just closed.
        var quarter = now.ToUnixTimeMilliseconds() / 900_000;
        var newQuarter = quarter != _lastQuarter && _lastQuarter != 0;
        if (newQuarter)
        {
            // The 15-minute close decides, against the levels of the hour that candle belongs to. Judged before the
            // levels roll over, so the hour's last quarter (closing on the hour) is still checked.
            foreach (var g in _hourSetups.GroupBy(s => s.Symbol))
            {
                var bars = await market.KlinesAsync(g.Key, "15m", 8, ct, _hourMs);
                var closed = bars.Where(b => b.CloseMs < now.ToUnixTimeMilliseconds() && b.OpenMs < _hourMs + 3_600_000).ToList();
                fired.AddRange(g.Where(s => CryptoRules.FirstCloseBeyond(s, closed)));
            }
        }
        var hourMs = now.ToUnixTimeMilliseconds() / 3_600_000 * 3_600_000;
        if (hourMs != _hourMs) await PrepareHourAsync(hourMs, ct);
        _lastQuarter = quarter;
        _prev = mid;

        // Retests: each breakout above arms one; minute ones are fed every closed minute, 15-minute ones every quarter.
        var nowMs = now.ToUnixTimeMilliseconds();
        foreach (var g in _retests.Where(t => !t.Done && (!t.Quarter || newQuarter)).GroupBy(t => (t.Parent.Symbol, t.Quarter)))
        {
            var bars = (await market.KlinesAsync(g.Key.Symbol, g.Key.Quarter ? "15m" : "1m", 3, ct)).Where(b => b.CloseMs < nowMs).ToList();
            foreach (var t in g)
                foreach (var b in bars)
                    if (t.Feed(b) is { } entry) fired.Add(entry);
        }
        _retests.RemoveAll(t => t.Done);
        foreach (var s in fired.Where(s => CryptoRules.RetestOf(s.Strategy) is not null).ToList())
            // Armed from the candle now forming, so the breakout candle itself never counts as the retest.
            _retests.Add(new CryptoRetestTracker(s, nowMs - nowMs % (s.Strategy == CryptoRules.Cross15m ? 900_000 : 60_000)));

        foreach (var s in fired)
            try { await SignalAsync(repo, s, book, now, today, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning("Crypto {Symbol}: {Message}", s.Symbol, ex.Message); }
    }

    private async Task PrepareAsync(DateOnly today, CancellationToken ct)
    {
        var coins = CryptoRules.CoinList.ToList();
        var setups = new List<CryptoSetup>();
        var smc = new List<CryptoSmcTracker>();
        foreach (var c in coins)
        {
            var daily = (await market.KlinesAsync(c, "1d", 120, ct)).Where(b => b.OpenMs < DayStart(today).ToUnixTimeMilliseconds()).ToList();
            setups.AddRange(CryptoRules.CrossSetups(c, daily));
            smc.AddRange(CryptoRules.SmcSetups(c, daily).Select(s => new CryptoSmcTracker(s, DayStart(today))));
        }
        (_coins, _setups, _smc, _day) = (coins, setups, smc, today);
        _prev = [];
        // A retest waits up to 24 hours, so armed ones carry over the day change.
        log.LogInformation("Crypto: {Coins} coins, {Setups} cross setups, {Smc} SMC setups for {Day}", coins.Count, setups.Count, smc.Count, today);
    }

    /// <summary>Levels for this hour from the hourly candles closed before it.</summary>
    private async Task PrepareHourAsync(long hourMs, CancellationToken ct)
    {
        var setups = new List<CryptoSetup>();
        foreach (var c in CryptoRules.CoinList)
            try
            {
                var hourly = (await market.KlinesAsync(c, "1h", 12, ct)).Where(b => b.OpenMs < hourMs).ToList();
                setups.AddRange(CryptoRules.HourSetups(c, hourly));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning("Crypto {Symbol} hourly: {Message}", c, ex.Message); }
        (_hourSetups, _hourMs) = (setups, hourMs);
        log.LogInformation("Crypto: {Setups} hourly setups for {Hour:HH:mm} UTC", setups.Count, DateTimeOffset.FromUnixTimeMilliseconds(hourMs));
    }

    private async Task SignalAsync(ICryptoRepository repo, CryptoSetup s, Dictionary<string, (decimal Bid, decimal Ask)> book,
        DateTimeOffset now, DateOnly today, CancellationToken ct)
    {
        if (!book.TryGetValue(s.Symbol, out var q)) return;
        var entry = s.Side == SignalSides.Buy ? q.Ask : q.Bid;
        var minutes = (await market.KlinesAsync(s.Symbol, "1m", 17, ct)).Where(b => b.CloseMs < now.ToUnixTimeMilliseconds()).ToList();
        var oi = await market.OpenInterestAsync(s.Symbol, 4, ct);
        var quarters = (await market.KlinesAsync(s.Symbol, "15m", 97, ct)).Where(b => b.CloseMs < now.ToUnixTimeMilliseconds()).ToList();
        if (quarters.Count > 0) quarters.RemoveAt(quarters.Count - 1); // the baseline excludes the window itself
        var flow = CryptoRules.Flow(s.Side, minutes, oi, quarters);
        var plan = CryptoRules.Plan(s, entry, out var why);
        var verdict = why ?? (CryptoRules.NeedsFlow(s.Strategy)
            ? flow.Passed switch { true => "entered", false => "flow_failed", null => "flow_not_judged" }
            : "entered");
        var id = await repo.TryInsertSignalAsync(new(0, s.Strategy, s.Symbol, s.Side, now, today, s.Level, entry, plan?.Stop, plan?.Target,
            flow.OiOk, flow.AggressionOk, flow.VolumeOk, flow.BuyShare, flow.Passed, verdict), ct);
        if (id is null || verdict != "entered" || plan is not var (stop, target)) return;

        var open = await repo.PositionsAsync(s.Strategy, true, ct);
        var closed = await repo.PositionsAsync(s.Strategy, false, ct);
        var taken = new List<string>();
        foreach (var lev in CryptoRules.Leverages)
        {
            var mine = open.Where(p => p.Leverage == lev).ToList();
            if (mine.Any(p => p.Symbol == s.Symbol)) { taken.Add($"{lev}x already holds"); continue; }
            var equity = CryptoRules.Capital + closed.Where(p => p.Leverage == lev && p.ExitTime != null).Sum(p => p.Pnl ?? 0)
                         + mine.Sum(p => p.Unrealized ?? 0);
            var used = mine.Sum(p => p.Margin);
            var notional = CryptoRules.Notional(equity, used, lev, entry, stop);
            if (notional < 1000) { taken.Add($"{lev}x no free margin"); continue; }
            await repo.InsertPositionAsync(new(0, id, s.Strategy, lev, s.Symbol, s.Side, now, entry, stop, target, notional,
                Math.Round(notional / lev, 2), now.AddDays(CryptoRules.HoldDays(s.Strategy)), entry, null, null, null, null), ct);
            taken.Add($"{lev}x");
        }
        await repo.UpdateVerdictAsync(id.Value, "entered " + string.Join(", ", taken), ct);
        log.LogInformation("Crypto {Strategy} {Side} {Symbol} at {Entry}: {Taken}", s.Strategy, s.Side, s.Symbol, entry, string.Join(", ", taken));
    }

    /// <summary>Stops and targets are checked against each closed minute's high and low, so wicks count. Stop first when both.</summary>
    private async Task ManageExitsAsync(ICryptoRepository repo, Dictionary<string, (decimal Bid, decimal Ask)> book, DateTimeOffset now, CancellationToken ct)
    {
        var open = await repo.PositionsAsync(null, true, ct);
        foreach (var g in open.GroupBy(p => p.Symbol))
        {
            if (!book.TryGetValue(g.Key, out var q)) continue;
            var since = g.Min(p => p.EntryTime).ToUnixTimeMilliseconds();
            var bars = (await market.KlinesAsync(g.Key, "1m", 3, ct)).Where(b => b.CloseMs < now.ToUnixTimeMilliseconds() && b.OpenMs >= since - 60_000).ToList();
            foreach (var p in g)
            {
                var buy = p.Side == SignalSides.Buy;
                var exitPx = buy ? q.Bid : q.Ask;
                var mine = bars.Where(b => b.CloseMs > p.EntryTime.ToUnixTimeMilliseconds()).ToList();
                decimal lo = mine.Count > 0 ? Math.Min(mine.Min(b => b.Low), exitPx) : exitPx;
                decimal hi = mine.Count > 0 ? Math.Max(mine.Max(b => b.High), exitPx) : exitPx;
                var liq = CryptoRules.Liquidation(p.Side, p.Entry, p.Leverage);
                (decimal Px, string Why)? exit =
                    buy ? lo <= liq ? (liq, "liquidated") : lo <= p.Stop ? (p.Stop, "stop") : hi >= p.Target ? (p.Target, "target") : null
                        : hi >= liq ? (liq, "liquidated") : hi >= p.Stop ? (p.Stop, "stop") : lo <= p.Target ? (p.Target, "target") : null;
                if (exit is null && now >= p.HoldUntil) exit = (exitPx, "time");
                if (exit is var (px, why))
                {
                    var pnl = why == "liquidated" ? -p.Margin : CryptoRules.Pnl(p.Side, p.Entry, px, p.Notional);
                    await repo.UpdatePositionAsync(p.Id, px, now, px, why, pnl, ct);
                    log.LogInformation("Crypto {Strategy} {Lev}x {Symbol} closed ({Why}) at {Px}: {Pnl}", p.Strategy, p.Leverage, p.Symbol, why, px, pnl);
                }
                else await repo.UpdatePositionAsync(p.Id, exitPx, null, null, null, null, ct);
            }
        }
    }
}

public sealed class CryptoQueryService(ICryptoRepository repo, CryptoEngine engine)
{
    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

    public async Task<CryptoStrategyView> ViewAsync(string strategy, CancellationToken ct)
    {
        var all = await repo.PositionsAsync(strategy, false, ct);
        var wallets = CryptoRules.Leverages.Select(lev => Wallet(strategy, lev, all.Where(p => p.Leverage == lev).ToList())).ToList();
        var watching = engine.Coins.ToList();
        return new(strategy, wallets, await repo.SignalsAsync(strategy, 300, ct), watching);
    }

    private static CryptoWalletView Wallet(string strategy, int lev, List<CryptoPositionRow> ps)
    {
        var open = ps.Where(p => p.ExitTime is null).OrderByDescending(p => p.EntryTime).ToList();
        var closed = ps.Where(p => p.ExitTime is not null).OrderByDescending(p => p.ExitTime).ToList();
        var realized = closed.Sum(p => p.Pnl ?? 0);
        var unreal = open.Sum(p => p.Unrealized ?? 0);
        var equity = CryptoRules.Capital + realized + unreal;
        var margin = open.Sum(p => p.Margin);
        var days = new List<CryptoDay>();
        var run = CryptoRules.Capital;
        decimal peak = run, dd = 0;
        var dates = ps.Select(p => DateOnly.FromDateTime(p.EntryTime.ToOffset(Ist).DateTime))
            .Concat(closed.Select(p => DateOnly.FromDateTime(p.ExitTime!.Value.ToOffset(Ist).DateTime))).Distinct().Order().ToList();
        foreach (var d in dates)
        {
            var today = closed.Where(p => DateOnly.FromDateTime(p.ExitTime!.Value.ToOffset(Ist).DateTime) == d).ToList();
            run += today.Sum(p => p.Pnl ?? 0);
            var eq = d == dates[^1] ? run + unreal : run;
            peak = Math.Max(peak, eq);
            dd = Math.Max(dd, peak > 0 ? (peak - eq) / peak * 100m : 0);
            days.Add(new(d, Math.Round(eq, 2), Math.Round(today.Sum(p => p.Pnl ?? 0), 2),
                ps.Count(p => DateOnly.FromDateTime(p.EntryTime.ToOffset(Ist).DateTime) == d), today.Count));
        }
        return new(strategy, lev, CryptoRules.Capital, Math.Round(equity, 2), Math.Round(equity - margin, 2), margin, Math.Round(realized, 2),
            Math.Round(unreal, 2), Math.Round((equity / CryptoRules.Capital - 1) * 100m, 2), Math.Round(dd, 2),
            closed.Count(p => p.Pnl > 0), closed.Count(p => p.Pnl <= 0), days, open, closed);
    }

    /// <summary>Candles for the chart, with times shifted to the IST clock like the stock charts.</summary>
    public static async Task<List<ChartBar>> ChartAsync(ICryptoMarket market, string symbol, string interval, CancellationToken ct)
    {
        var (iv, n) = interval switch { "5m" => ("5m", 288), "1d" => ("1d", 180), "15m" => ("15m", 300), _ => ("1h", 300) };
        var bars = await market.KlinesAsync(symbol.ToUpperInvariant(), iv, n, ct);
        return bars.Select(b => new ChartBar(b.OpenMs / 1000 + 19800, b.Open, b.High, b.Low, b.Close, (long)b.Volume)).ToList();
    }
}
