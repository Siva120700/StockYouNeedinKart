using Microsoft.Extensions.Logging;
using StockYouNeed.Application.Abstractions;

namespace StockYouNeed.Application.Paper;

public sealed record PaperWallet(string Strategy, DateOnly StartDate, PaperState State);

public sealed record PaperBacktestResult(
    string Strategy, DateOnly From, DateOnly To, PaperStats Stats, decimal? NiftyReturnPct,
    List<PaperTrade> Trades, List<PaperEquityPoint> Equity);

public sealed record PaperWalletView(
    string Strategy, DateOnly StartDate, decimal Capital, decimal Cash, decimal Equity, DateTime? LastTime, PaperStats Stats,
    List<PaperPosition> Positions, List<PaperSignal> Pending, List<PaperTrade> Trades, List<PaperEquityPoint> EquityCurve);

public interface IPaperRepository
{
    Task UpsertBarsAsync(Guid instrumentId, string interval, IReadOnlyList<AngelCandle> candles, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, DateTime>> LastBarTimesAsync(string interval, CancellationToken ct = default);
    Task<PaperUniverse> LoadDailyAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PaperWallet>> GetWalletsAsync(Guid userId, CancellationToken ct = default);
    Task SaveWalletAsync(Guid userId, PaperWallet wallet, CancellationToken ct = default);
    Task<IReadOnlyList<Guid>> GetWalletUsersAsync(CancellationToken ct = default);
    Task SaveBacktestAsync(Guid userId, PaperBacktestResult result, CancellationToken ct = default);
}

public sealed class PaperTradingService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly IPaperRepository _repo;
    private readonly IInstrumentRepository _instruments;
    private readonly IAngelMarketDataClient _angel;
    private readonly ILogger<PaperTradingService> _log;

    public PaperTradingService(
        IPaperRepository repo, IInstrumentRepository instruments, IAngelMarketDataClient angel,
        ILogger<PaperTradingService> log)
    {
        _repo = repo;
        _instruments = instruments;
        _angel = angel;
        _log = log;
    }

    /// <summary>Latest weekday whose session is certainly complete (NSE closes 15:30 IST).</summary>
    public static DateOnly LastCompleteDate(DateTimeOffset utcNow)
    {
        var ist = utcNow.ToOffset(TimeSpan.FromHours(5.5));
        var d = DateOnly.FromDateTime(ist.DateTime);
        if (ist.Hour < 16) d = d.AddDays(-1);
        while (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) d = d.AddDays(-1);
        return d;
    }

    /// <summary>Fetch missing daily candles, retrying empty responses (the client returns an empty list when rate-limited).</summary>
    public async Task<(int Ok, List<string> Failed)> SyncAsync(CancellationToken ct = default)
    {
        var tokens = (await _instruments.GetActiveTokensForUniversesAsync(ct))
            .Concat(await _instruments.GetActiveTokensForSectorsAsync(ct))
            .GroupBy(t => t.InstrumentId).Select(g => g.First()).ToList();
        var last = await _repo.LastBarTimesAsync("1d", ct);
        var complete = LastCompleteDate(DateTimeOffset.UtcNow);
        var to = complete.ToDateTime(new TimeOnly(15, 30));
        var ok = 0;
        var failed = new List<string>();
        foreach (var t in tokens)
        {
            DateTime? have = last.TryGetValue(t.InstrumentId, out var lt) ? lt.ToUniversalTime().Date : null;
            if (have is DateTime hv && DateOnly.FromDateTime(hv) >= complete) { ok++; continue; }
            var from = have?.AddDays(-7) ?? to.Date.AddDays(-(AngelHistoricalLimits.OneDay - 10));
            IReadOnlyList<AngelCandle> candles = [];
            for (var attempt = 0; attempt < 5 && candles.Count == 0; attempt++)
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(2 << attempt), ct);
                try
                {
                    candles = await _angel.GetDailyCandlesAsync(t.Exchange, t.SymbolToken, from, to, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning("Paper sync {Symbol} attempt {N}: {Message}", t.AppSymbol, attempt + 1, ex.Message);
                }
            }
            if (candles.Count == 0) { failed.Add(t.AppSymbol); continue; }
            await _repo.UpsertBarsAsync(t.InstrumentId, "1d", candles.Where(c => c.TradeDate <= complete).ToList(), ct);
            ok++;
        }
        _log.LogInformation("Paper sync: {Ok} ok, {Failed} failed {Names}", ok, failed.Count, string.Join(",", failed));
        return (ok, failed);
    }

    public async Task<PaperBacktestResult> BacktestAsync(
        Guid userId, string strategy, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        Require(strategy);
        var u = await _repo.LoadDailyAsync(ct);
        var cfg = PaperStrategies.ConfigFor(strategy);
        var s = PaperBacktester.Run(u, from, to, cfg, d =>
        {
            ct.ThrowIfCancellationRequested();
            return PaperStrategies.Evaluate(strategy, u, d);
        });
        if (s.Equity.Count == 0)
            throw new InvalidOperationException("No paper history for that range. Sync history first.");
        var n = u.Nifty?.Bars.Where(b => b.TradeDate >= from && b.TradeDate <= to).ToList();
        var r = new PaperBacktestResult(strategy, from, to, PaperStats.From(s, cfg.Capital),
            n is { Count: > 1 } ? Math.Round((n[^1].Close / n[0].Open - 1) * 100, 2) : null, s.Trades, s.Equity);
        await _repo.SaveBacktestAsync(userId, r, ct);
        return r;
    }

    /// <summary>Start (or restart, discarding its history) the wallet at Rs 3,00,000. Trades only from the next session on.</summary>
    public async Task<PaperWalletView> ResetAsync(Guid userId, string strategy, CancellationToken ct = default)
    {
        Require(strategy);
        await Gate.WaitAsync(ct);
        try
        {
            var u = await _repo.LoadDailyAsync(ct);
            if (u.Dates.Count == 0) throw new InvalidOperationException("No paper history. Sync history first.");
            var cfg = PaperStrategies.ConfigFor(strategy);
            var d = u.Dates[^1];
            var w = new PaperWallet(strategy, d, new PaperState { Cash = cfg.Capital });
            PaperEngine.Step(w.State, cfg, d.ToDateTime(TimeOnly.MinValue), u.BarsOn(d),
                PaperStrategies.Evaluate(strategy, u, d).Entries);
            await _repo.SaveWalletAsync(userId, w, ct);
            return View(w);
        }
        finally { Gate.Release(); }
    }

    public async Task<IReadOnlyList<PaperWalletView>> GetAsync(Guid userId, CancellationToken ct = default)
        => (await _repo.GetWalletsAsync(userId, ct)).Select(View).ToList();

    /// <summary>Apply every completed session since the last one. Safe to call repeatedly.</summary>
    public async Task AdvanceAllAsync(CancellationToken ct = default)
    {
        var users = await _repo.GetWalletUsersAsync(ct);
        if (users.Count == 0) return;
        await Gate.WaitAsync(ct);
        try
        {
            var sync = await SyncAsync(ct);
            // A partial session must not be applied: a held stock without its bar would skip its stop for good.
            if (sync.Failed.Count > 0)
                throw new InvalidOperationException($"Not advanced; no data for {string.Join(", ", sync.Failed)}. Retry later.");
            var u = await _repo.LoadDailyAsync(ct);
            foreach (var user in users)
            foreach (var w in await _repo.GetWalletsAsync(user, ct))
            {
                if (w.State.LastTime is not DateTime lt) continue;
                var last = DateOnly.FromDateTime(lt);
                foreach (var d in u.Dates.Where(d => d > last))
                {
                    var bars = u.BarsOn(d);
                    if (bars.Count < u.Stocks.Count * 0.95)
                        throw new InvalidOperationException(
                            $"{d:yyyy-MM-dd} is incomplete ({bars.Count}/{u.Stocks.Count} stocks). Retry later.");
                    var r = PaperStrategies.Evaluate(w.Strategy, u, d);
                    PaperEngine.Step(w.State, PaperStrategies.ConfigFor(w.Strategy), d.ToDateTime(TimeOnly.MinValue),
                        bars, r.Entries, r.Exits);
                }
                await _repo.SaveWalletAsync(user, w, ct);
            }
        }
        finally { Gate.Release(); }
    }

    private static PaperWalletView View(PaperWallet w)
    {
        var cap = PaperStrategies.ConfigFor(w.Strategy).Capital;
        return new(w.Strategy, w.StartDate, cap, w.State.Cash, w.State.CurrentEquity, w.State.LastTime,
            PaperStats.From(w.State, cap), w.State.Positions,
            w.State.Pending.Where(p => p.Side == Domain.SignalSides.Buy && TradeRules.Allows(p.Side, p.Entry, p.Stop)).OrderByDescending(p => p.Score).Take(20).ToList(),
            w.State.Trades, w.State.Equity);
    }

    private static void Require(string strategy)
    {
        if (!PaperStrategies.All.Contains(strategy))
            throw new ArgumentException($"Unknown paper strategy '{strategy}'.");
    }
}
