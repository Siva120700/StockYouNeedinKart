using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StockYouNeed.Application.Abstractions;
using StockYouNeed.Application.OptionsIntraday;
using StockYouNeed.Application.Paper;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.OrderFlow;

public sealed record FlowContract(Guid InstrumentId, string Symbol, string Token, DateOnly Expiry, int LotSize);

public sealed record FlowOption(Guid InstrumentId, string Token, DateOnly Expiry, string OptionType, decimal Strike);

public sealed record FlowSnapshot(
    Guid InstrumentId, string Token, DateOnly Expiry, FlowSample Sample, long? TotBuy, long? TotSell, string? Depth);

public sealed record FlowOptionSnapshot(FlowOption Contract, AngelQuote Quote);

public sealed class FlowCandidate
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateOnly TradeDate { get; set; }
    public Guid InstrumentId { get; set; }
    public string Symbol { get; set; } = "";
    public string Strategy { get; set; } = FlowRules.FreshCross;
    public string Side { get; set; } = "";
    public string Sector { get; set; } = "";
    public int SectorScore { get; set; }
    public string SymbolToken { get; set; } = "";
    public DateOnly Expiry { get; set; }
    public int LotSize { get; set; }
    public DateTimeOffset EntryTime { get; set; }
    public decimal Entry { get; set; }
    public decimal Basis { get; set; }
    public decimal InitialStop { get; set; }
    public decimal Stop { get; set; }
    public decimal Target { get; set; }
    public FlowChecks Checks { get; set; } = new(null, null, null, null);
    public DateTimeOffset? ExitTime { get; set; }
    public decimal? Exit { get; set; }
    public string? ExitReason { get; set; }
    public decimal? NetPct { get; set; }
    public bool InWallet { get; set; }
    public int? Lots { get; set; }
    public decimal? Margin { get; set; }
    public decimal? LastPrice { get; set; }
    public decimal? Pnl { get; set; }
}

public sealed record WalletTotals(decimal Realized, decimal RealizedToday, int Opened, int Closed);

public interface IOrderFlowRepository
{
    /// <summary>Database lock held until disposed; null when another process already records.</summary>
    Task<IAsyncDisposable?> TryLockAsync(CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, string>> SectorsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<FlowContract>> FuturesAsync(DateOnly today, CancellationToken ct = default);
    Task<IReadOnlyList<FlowOption>> NearestOptionsAsync(DateOnly today, CancellationToken ct = default);
    Task<DateTimeOffset?> ContractsUpdatedAtAsync(CancellationToken ct = default);
    Task InsertSnapshotsAsync(IReadOnlyList<FlowSnapshot> rows, CancellationToken ct = default);
    Task InsertOptionSnapshotsAsync(DateTimeOffset time, IReadOnlyList<FlowOptionSnapshot> rows, CancellationToken ct = default);
    /// <summary>Average volume of the same clock window over recent sessions; null with fewer than 5 sessions.</summary>
    Task<decimal?> NormalVolumeAsync(Guid instrumentId, DateTimeOffset now, CancellationToken ct = default);
    /// <summary>False when that stock and side were already logged today for that strategy.</summary>
    Task<bool> InsertCandidateAsync(FlowCandidate c, CancellationToken ct = default);
    Task UpdateCandidateAsync(FlowCandidate c, CancellationToken ct = default);
    Task<IReadOnlyList<FlowCandidate>> OpenCandidatesAsync(CancellationToken ct = default);
    /// <summary>Per wallet family: realized rupees overall and today, and wallet trades opened and closed today.</summary>
    Task<IReadOnlyDictionary<string, WalletTotals>> WalletTotalsAsync(DateOnly today, CancellationToken ct = default);
    Task UpsertWalletDayAsync(string family, WalletDay day, CancellationToken ct = default);
    Task<IReadOnlyList<StrategyWalletView>> WalletViewsAsync(CancellationToken ct = default);
    /// <summary>Closes of today's completed hourly cash candles, per stock, oldest first.</summary>
    Task<IReadOnlyDictionary<Guid, List<decimal>>> TodayHourClosesAsync(DateTimeOffset now, CancellationToken ct = default);
    /// <summary>Cash-price candles for one stock: "1d" (~6 months), "1h" (~1 month) or "5m" (recorded today).</summary>
    Task<IReadOnlyList<ChartBar>> ChartBarsAsync(string symbol, string interval, CancellationToken ct = default);
}

/// <summary>
/// Records futures and option order flow and paper-trades the fresh two-day cross and SMC setups. It only reads quotes; there is no
/// order placement here.
/// </summary>
public sealed class OrderFlowRecorder
{
    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    private const int QuotesPerCall = 50;
    private const int OptionCallsPerMinute = 8;
    private const int StrikesEachSide = 5;

    private readonly IServiceScopeFactory _scopes;
    private readonly IAngelMarketDataClient _angel;
    private readonly ILogger<OrderFlowRecorder> _log;

    private DateOnly? _prepared;
    private Dictionary<Guid, FlowContract> _front = [];
    private Dictionary<string, FlowContract> _byToken = [];
    private Dictionary<Guid, AngelTokenRow> _cash = [];
    private Dictionary<Guid, Guid[]> _peers = [];
    private Dictionary<Guid, FlowSetup> _setups = [];
    private Dictionary<Guid, FlowOption[]> _options = [];
    private Dictionary<Guid, List<SmcTracker>> _smc = [];
    private Dictionary<Guid, List<FlowSetup>> _hourly = [];
    private readonly Dictionary<Guid, HourState> _hours = [];
    private IReadOnlyDictionary<Guid, List<decimal>> _earlier = new Dictionary<Guid, List<decimal>>();

    private sealed class HourState
    {
        public int Slot = -1;
        public decimal Close;
        public DateTimeOffset Time;
        public long Volume;
        public decimal Flow;
        public readonly HashSet<string> Done = [];
    }
    private List<FlowCandidate> _open = [];
    private readonly Dictionary<Guid, List<FlowSample>> _samples = [];
    private int _optionCursor;

    /// <summary>Replaced only by tests.</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    public OrderFlowRecorder(IServiceScopeFactory scopes, IAngelMarketDataClient angel, ILogger<OrderFlowRecorder> log)
    {
        _scopes = scopes;
        _angel = angel;
        _log = log;
    }

    /// <summary>NSE weekday clock. Preparation starts before the bell.</summary>
    public static bool IsBetween(DateTimeOffset now, TimeOnly from, TimeOnly to)
    {
        var t = now.ToOffset(Ist);
        var c = TimeOnly.FromDateTime(t.DateTime);
        return t.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && c >= from && c < to;
    }

    /// <summary>Contracts, history, sector ranks, setups and trailed stops for today. Safe to call repeatedly.</summary>
    public async Task PrepareAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(now.ToOffset(Ist).DateTime);
        if (_prepared == today) return;
        await using var scope = _scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var repo = sp.GetRequiredService<IOrderFlowRepository>();

        var updated = await repo.ContractsUpdatedAtAsync(ct);
        if (updated is null || DateOnly.FromDateTime(updated.Value.ToOffset(Ist).DateTime) != today)
            await sp.GetRequiredService<NfoSyncService>().SyncUniverseNfoAsync(ct);

        var futures = await repo.FuturesAsync(today, ct);
        if (futures.Count == 0) throw new InvalidOperationException("No stock futures contracts available.");
        _byToken = futures.ToDictionary(f => f.Token);
        // Skip a contract about to expire: its OI reflects rollover, not new positioning.
        _front = futures.GroupBy(f => f.InstrumentId).ToDictionary(g => g.Key,
            g => g.OrderBy(f => f.Expiry).FirstOrDefault(f => f.Expiry >= today.AddDays(5)) ?? g.MaxBy(f => f.Expiry)!);
        _cash = (await sp.GetRequiredService<IInstrumentRepository>().GetActiveTokensForUniversesAsync(ct))
            .GroupBy(t => t.InstrumentId).ToDictionary(g => g.Key, g => g.First());
        _options = (await repo.NearestOptionsAsync(today, ct)).GroupBy(o => o.InstrumentId)
            .ToDictionary(g => g.Key, g => g.ToArray());

        var sectors = await repo.SectorsAsync(ct);
        _peers = [];
        foreach (var g in sectors.Where(s => _front.ContainsKey(s.Key)).GroupBy(s => s.Value, s => s.Key))
        {
            var ids = g.ToArray();
            foreach (var id in ids) _peers[id] = ids;
        }
        _samples.Clear();
        _open = (await repo.OpenCandidatesAsync(ct)).ToList();
        _setups = [];
        _smc = [];
        _hourly = [];
        _hours.Clear();
        _earlier = await repo.TodayHourClosesAsync(now, ct);

        // Record even if history is unavailable; only the setups and trailing depend on it.
        try
        {
            var sync = await sp.GetRequiredService<PaperTradingService>().SyncAsync(ct);
            if (sync.Failed.Count > 0)
                _log.LogWarning("Order flow: no fresh history for {Names}", string.Join(", ", sync.Failed));
            var u = await sp.GetRequiredService<IPaperRepository>().LoadDailyAsync(ct);
            var date = u.Dates.LastOrDefault(d => d < today);
            if (date < today.AddDays(-6)) throw new InvalidOperationException($"Daily history ends {date:yyyy-MM-dd}.");
            _setups = FlowRules.Setups(u, date, sectors).Where(s => _front.ContainsKey(s.InstrumentId))
                .ToDictionary(s => s.InstrumentId);
            _smc = SmcRules.Setups(u, date, sectors).Where(s => _front.ContainsKey(s.InstrumentId))
                .GroupBy(s => s.InstrumentId).ToDictionary(g => g.Key, g => g.Select(s => new SmcTracker(s)).ToList());
            _hourly = HourlyRules.Setups(u, date, sectors).Where(s => _front.ContainsKey(s.InstrumentId))
                .GroupBy(s => s.InstrumentId).ToDictionary(g => g.Key, g => g.ToList());
            // SMC stops are fixed at the zone; only the fresh cross trails.
            foreach (var c in _open.Where(c => c.Strategy == FlowRules.FreshCross))
            {
                var s = u.Stocks.FirstOrDefault(x => x.Id == c.InstrumentId);
                var i = s?.IndexOf(date) ?? -1;
                if (s is null || i < 1 || date < c.TradeDate) continue;
                c.Stop = FlowRules.Trail(c.Side, c.Stop, s.Bars[i].Close, s.Bars[i - 1].Close, c.Basis);
                await repo.UpdateCandidateAsync(c, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Order flow: recording without setups today. {Message}", ex.Message);
        }
        _prepared = today;
        _log.LogInformation("Order flow ready: {F} futures, {O} option underlyings, {S} cross setups, {M} SMC setups, {H} hourly setups, {P} open paper trades",
            _front.Count, _options.Count, _setups.Count, _smc.Values.Sum(l => l.Count), _hourly.Values.Sum(l => l.Count), _open.Count);
    }

    /// <summary>One minute's sweep. Returns the number of futures recorded.</summary>
    public async Task<int> SweepAsync(CancellationToken ct = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IOrderFlowRepository>();

        // Cash and future are requested together so the basis compares prices from the same moment.
        var futures = _front.Values.Concat(_open.Where(c => _byToken.ContainsKey(c.SymbolToken))
            .Select(c => _byToken[c.SymbolToken])).DistinctBy(f => f.Token).ToList();
        var spot = new Dictionary<Guid, decimal>();
        var quotes = new Dictionary<string, (AngelQuote Q, DateTimeOffset T)>();
        foreach (var part in futures.Chunk(QuotesPerCall / 2))
        {
            var ask = new Dictionary<string, IReadOnlyList<string>> { ["NFO"] = part.Select(f => f.Token).ToArray() };
            var cash = part.Where(f => _cash.ContainsKey(f.InstrumentId)).Select(f => _cash[f.InstrumentId])
                .DistinctBy(t => t.SymbolToken).ToList();
            if (cash.Count > 0) ask["NSE"] = cash.Select(t => t.SymbolToken).ToArray();
            var ids = cash.ToDictionary(t => t.SymbolToken, t => t.InstrumentId);
            var got = await QuoteAsync(ask, ct);
            var at = Clock();
            foreach (var q in got)
            {
                if (q.Exchange.Equals("NFO", StringComparison.OrdinalIgnoreCase)) quotes[q.SymbolToken] = (q, at);
                else if (ids.TryGetValue(q.SymbolToken, out var id) && q.Ltp is > 0) spot[id] = q.Ltp.Value;
            }
        }

        var rows = new List<FlowSnapshot>();
        foreach (var f in futures)
        {
            if (!quotes.TryGetValue(f.Token, out var x) || x.Q.Ltp is not > 0) continue;
            // On a holiday the feed repeats the last session's quote: never record it as today's.
            if (!TradedToday(x.Q.RawJson, x.T)) continue;
            var sample = new FlowSample(x.T, x.Q.Ltp.Value, x.Q.TradeVolume ?? 0, x.Q.OpenInterest ?? 0,
                x.Q.BestBid, x.Q.BestAsk, spot.TryGetValue(f.InstrumentId, out var s) ? s : null);
            var (tb, ts, depth) = Book(x.Q.RawJson);
            rows.Add(new FlowSnapshot(f.InstrumentId, f.Token, f.Expiry, sample, tb, ts, depth));
        }
        await repo.InsertSnapshotsAsync(rows, ct);

        foreach (var r in rows) await ManageAsync(repo, r, ct);

        // Update every stock's window first: the sector check must see all peers at the same minute.
        var now = new List<(FlowSnapshot Row, FlowSample? Prev)>();
        foreach (var r in rows.Where(r => _front[r.InstrumentId].Token == r.Token))
        {
            if (!_samples.TryGetValue(r.InstrumentId, out var l)) _samples[r.InstrumentId] = l = [];
            now.Add((r, l.Count > 0 ? l[^1] : null));
            l.Add(r.Sample);
            if (l.Count > 60) l.RemoveAt(0);
        }
        foreach (var (r, prev) in now) await DetectAsync(repo, r, prev, ct);
        await HourlyAsync(repo, now.Select(x => x.Row).ToList(), ct);
        await SnapshotWalletsAsync(repo, rows, ct);
        return rows.Count;
    }

    private async Task DetectAsync(IOrderFlowRepository repo, FlowSnapshot r, FlowSample? prev, CancellationToken ct)
    {
        var clock = TimeOnly.FromDateTime(r.Sample.Time.ToOffset(Ist).DateTime);
        if (_setups.TryGetValue(r.InstrumentId, out var cross) && FlowRules.Crossed(cross, prev, r.Sample, clock))
        {
            _setups.Remove(r.InstrumentId);
            await EnterAsync(repo, r, cross, ct);
        }
        if (r.Sample.Spot is not decimal spot || !_smc.TryGetValue(r.InstrumentId, out var trackers)) return;
        var ready = FlowRules.Window(_samples[r.InstrumentId]) is not null;
        foreach (var t in trackers.ToList())
        {
            var step = t.Next(spot, clock, ready);
            if (step == SmcTracker.Step.Wait) continue;
            trackers.Remove(t);
            if (step == SmcTracker.Step.Enter) await EnterAsync(repo, r, t.Setup, ct);
        }
    }

    /// <summary>Closes each stock's 15-minute candle on the first sample of the next one, then judges the cross.</summary>
    private async Task HourlyAsync(IOrderFlowRepository repo, List<FlowSnapshot> rows, CancellationToken ct)
    {
        var closed = new List<(FlowSnapshot Row, HourState State, decimal Close)>();
        foreach (var r in rows)
        {
            if (r.Sample.Spot is not decimal spot) continue;
            var slot = HourlyRules.Slot(TimeOnly.FromDateTime(r.Sample.Time.ToOffset(Ist).DateTime));
            if (!_hours.TryGetValue(r.InstrumentId, out var h))
            {
                _hours[r.InstrumentId] = h = new HourState();
                // Started mid-session: a stock already past its level, or whose earlier hour closed past it, has had
                // its first close beyond. Entering on a later one would be a different, late trade.
                if (slot > 0 && _hourly.TryGetValue(r.InstrumentId, out var mine))
                    foreach (var s in mine)
                        if (HourlyRules.ClosedBeyond(s, spot)
                            || (_earlier.TryGetValue(r.InstrumentId, out var cl) && cl.Any(c => HourlyRules.ClosedBeyond(s, c))))
                            h.Done.Add(s.Side);
            }
            else
            {
                h.Flow += HourlyRules.FlowStep(h.Close, spot, h.Volume, r.Sample.Volume);
                // The candle just ended counts only if it was recorded up to its last minutes.
                if (slot == h.Slot + 1 && slot <= HourlyRules.LastEntrySlot
                    && TimeOnly.FromDateTime(h.Time.ToOffset(Ist).DateTime) >= HourlyRules.SlotStart(slot).AddMinutes(-3))
                    closed.Add((r, h, h.Close));
            }
            h.Slot = slot;
            h.Close = spot;
            h.Time = r.Sample.Time;
            h.Volume = r.Sample.Volume;
        }
        // Sector flow is read only after every stock's flow for this minute is in. Many stocks close beyond their
        // level in the same minute and the wallet holds only a few, so the best reward to risk goes first.
        var due = new List<(FlowSnapshot R, HourState H, FlowSetup S, decimal Rr)>();
        foreach (var (r, h, close) in closed)
        {
            if (!_hourly.TryGetValue(r.InstrumentId, out var setups)) continue;
            foreach (var s in setups.Where(s => !h.Done.Contains(s.Side) && HourlyRules.ClosedBeyond(s, close)))
            {
                var x = r.Sample;
                var entry = (s.Side == SignalSides.Buy ? x.Ask : x.Bid) ?? x.Ltp;
                var basis = x.Ltp - (x.Spot ?? x.Ltp);
                var rr = HourlyRules.Plan(s.Side, entry, s.Level, s.Stop, s.MovePct, basis) is var (st, tg) && entry != st
                    ? Math.Abs(tg - entry) / Math.Abs(entry - st) : 0m;
                due.Add((r, h, s, rr));
            }
        }
        foreach (var (r, h, s, _) in due.OrderByDescending(d => d.Rr).ThenBy(d => d.S.Symbol, StringComparer.Ordinal))
        {
            {
                h.Done.Add(s.Side);
                var agrees = HourlyRules.SectorAgrees(s.Side, s.Sector == "" || !_peers.TryGetValue(r.InstrumentId, out var p)
                    ? null : p.Select(id => _hours.TryGetValue(id, out var q) ? q.Flow : 0m));
                if (agrees == false)
                {
                    _log.LogInformation("Order flow skipped {Strategy} {Symbol}: sector flow against", s.Strategy, s.Symbol);
                    continue;
                }
                await EnterAsync(repo, r, s, ct);
            }
        }
    }

    private async Task EnterAsync(IOrderFlowRepository repo, FlowSnapshot r, FlowSetup s, CancellationToken ct)
    {
        var x = r.Sample;
        var ist = x.Time.ToOffset(Ist);
        var family = WalletRules.Family(s.Strategy);
        var smc = family == WalletRules.Smc;
        // One open trade per stock in each strategy family, whichever setup comes first.
        if (_open.Any(c => c.InstrumentId == r.InstrumentId && WalletRules.Family(c.Strategy) == family)) return;
        // Entry pays the spread. Without a two-sided quote there is no price anyone could have got.
        if (x.Bid is not > 0 || x.Ask is not > 0 || x.Spot is not decimal spot) return;
        var d = s.Side == SignalSides.Buy ? 1 : -1;
        var entry = d > 0 ? x.Ask.Value : x.Bid.Value;
        var basis = x.Ltp - spot;
        var stop = s.Stop + basis;
        var target = smc ? entry + (entry - stop) * SmcRules.TargetR : entry * (1 + d * s.MovePct);
        if (family == HourlyRules.Strategy)
        {
            if (HourlyRules.Plan(s.Side, entry, s.Level, s.Stop, s.MovePct, basis) is not var (st, tg))
            {
                _log.LogInformation("Order flow skipped {Strategy} {Symbol}: under 1.5 reward to risk", s.Strategy, s.Symbol);
                return;
            }
            (stop, target) = (st, tg);
        }
        else if (!FlowRules.StopAllowed(s.Strategy, s.Side, entry, stop))
        {
            _log.LogInformation("Order flow skipped {Strategy} {Symbol}: stop {Pct:F2}% from entry", s.Strategy, s.Symbol,
                TradeRules.StopPct(s.Side, entry, stop));
            return;
        }

        var w = FlowRules.Window(_samples[r.InstrumentId]);
        var peers = _peers.TryGetValue(r.InstrumentId, out var p) ? p : [];
        var c = new FlowCandidate
        {
            TradeDate = DateOnly.FromDateTime(ist.DateTime), InstrumentId = s.InstrumentId, Symbol = s.Symbol,
            Strategy = s.Strategy, Side = s.Side, Sector = s.Sector, SectorScore = s.SectorScore, SymbolToken = r.Token, Expiry = r.Expiry,
            LotSize = _front[r.InstrumentId].LotSize, EntryTime = x.Time, Entry = entry, Basis = basis,
            InitialStop = stop, Stop = stop, Target = target,
            Checks = new(FlowRules.OiOk(s.Side, w), FlowRules.AggressionOk(s.Side, w),
                FlowRules.VolumeOk(w, await repo.NormalVolumeAsync(s.InstrumentId, x.Time, ct)),
                FlowRules.SectorOk(s.Side, peers.Select(id =>
                    _samples.TryGetValue(id, out var l) ? FlowRules.Window(l) : null)))
        };
        if (!await repo.InsertCandidateAsync(c, ct)) return;
        _open.Add(c);
        // SMC and hourly cross need order flow to pass; fresh cross trades on the cross alone. Everything else stays
        // as a paper record with its checks, so passed and rejected trades can be compared.
        if (c.Checks.Passed == true || !WalletRules.NeedsOrderFlow(c.Strategy))
        {
            var (equity, margin) = await WalletStateAsync(repo, family, ct);
            var lots = WalletRules.Lots(equity, margin, c.Entry, c.InitialStop, c.LotSize);
            if (lots > 0)
            {
                c.InWallet = true;
                c.Lots = lots;
                c.Margin = WalletRules.Margin(c.Entry, lots, c.LotSize);
                c.LastPrice = c.Entry;
                await repo.UpdateCandidateAsync(c, ct);
            }
            else _log.LogInformation("Wallet {Family}: {Symbol} does not fit (equity {Equity:N0}, margin used {Margin:N0})",
                family, c.Symbol, equity, margin);
        }
        _log.LogInformation("Order flow {Strategy} {Side} {Symbol} ({Sector}) @ {Entry}: passed={Passed} {Checks}",
            c.Strategy, c.Side, c.Symbol, c.Sector, c.Entry, c.Checks.Passed, c.Checks);
    }

    private async Task ManageAsync(IOrderFlowRepository repo, FlowSnapshot r, CancellationToken ct)
    {
        foreach (var c in _open.Where(c => c.SymbolToken == r.Token).ToList())
        {
            var x = r.Sample;
            var d = c.Side == SignalSides.Buy ? 1 : -1;
            var quote = d > 0 ? x.Bid : x.Ask;
            if (quote is not > 0) continue;
            var price = quote.Value;
            var ist = x.Time.ToOffset(Ist);
            var today = DateOnly.FromDateTime(ist.DateTime);
            var late = TimeOnly.FromDateTime(ist.DateTime) >= new TimeOnly(15, 15);
            var reason = (price - c.Stop) * d <= 0 ? "stop"
                : (price - c.Target) * d >= 0 ? "target"
                : late && today >= c.Expiry.AddDays(-1) ? "expiry"
                : late && today >= c.TradeDate.AddDays(WalletRules.MaxHoldDays(c.Strategy) * 7 / 5) ? "time" : null;
            if (reason is null) continue;
            c.ExitTime = x.Time;
            c.Exit = price;
            c.ExitReason = reason;
            c.NetPct = FlowRules.NetPct(c.Side, c.Entry, price);
            c.LastPrice = price;
            if (c.InWallet) c.Pnl = WalletRules.Pnl(c.Side, c.Entry, price, c.Lots ?? 0, c.LotSize);
            await repo.UpdateCandidateAsync(c, ct);
            _open.Remove(c);
        }
    }

    private async Task<(decimal Equity, decimal Margin)> WalletStateAsync(IOrderFlowRepository repo, string family, CancellationToken ct)
    {
        var totals = await repo.WalletTotalsAsync(DateOnly.FromDateTime(Clock().ToOffset(Ist).DateTime), ct);
        var open = _open.Where(c => c.InWallet && WalletRules.Family(c.Strategy) == family).ToList();
        var realized = totals.TryGetValue(family, out var t) ? t.Realized : 0;
        var unrealized = open.Sum(c => WalletRules.Pnl(c.Side, c.Entry, c.LastPrice ?? c.Entry, c.Lots ?? 0, c.LotSize));
        return (WalletRules.Capital + realized + unrealized, open.Sum(c => c.Margin ?? 0));
    }

    /// <summary>Marks open wallet trades at the price they could be closed at and rewrites today's row for each wallet.</summary>
    private async Task SnapshotWalletsAsync(IOrderFlowRepository repo, List<FlowSnapshot> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        var px = rows.ToDictionary(r => r.Token, r => r.Sample);
        foreach (var c in _open.Where(c => c.InWallet && px.ContainsKey(c.SymbolToken)))
        {
            var q = c.Side == SignalSides.Buy ? px[c.SymbolToken].Bid : px[c.SymbolToken].Ask;
            c.LastPrice = q is > 0 ? q.Value : px[c.SymbolToken].Ltp;
            c.Pnl = WalletRules.Pnl(c.Side, c.Entry, c.LastPrice.Value, c.Lots ?? 0, c.LotSize);
            await repo.UpdateCandidateAsync(c, ct);
        }
        var today = DateOnly.FromDateTime(rows[0].Sample.Time.ToOffset(Ist).DateTime);
        var totals = await repo.WalletTotalsAsync(today, ct);
        foreach (var family in WalletRules.Families)
        {
            var open = _open.Where(c => c.InWallet && WalletRules.Family(c.Strategy) == family).ToList();
            var t = totals.TryGetValue(family, out var v) ? v : new WalletTotals(0, 0, 0, 0);
            var unrealized = open.Sum(c => c.Pnl ?? 0);
            var margin = open.Sum(c => c.Margin ?? 0);
            var equity = WalletRules.Capital + t.Realized + unrealized;
            await repo.UpsertWalletDayAsync(family, new WalletDay(today, equity, equity - margin, margin, t.RealizedToday,
                t.Realized, unrealized, open.Count, t.Opened, t.Closed), ct);
        }
    }

    /// <summary>A few option batches per minute, cycling through every underlying's strikes nearest the money.</summary>
    public async Task<int> SweepOptionsAsync(DateTimeOffset deadline, CancellationToken ct = default)
    {
        var near = _options.OrderBy(o => o.Key).SelectMany(o =>
        {
            if (!_samples.TryGetValue(o.Key, out var l) || l.Count == 0) return Enumerable.Empty<FlowOption>();
            var price = l[^1].Spot ?? l[^1].Ltp;
            var strikes = o.Value.Select(x => x.Strike).Distinct().OrderBy(k => Math.Abs(k - price))
                .Take(2 * StrikesEachSide + 1).ToHashSet();
            return o.Value.Where(x => strikes.Contains(x.Strike));
        }).ToArray();
        if (near.Length == 0) return 0;
        await using var scope = _scopes.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IOrderFlowRepository>();
        var n = 0;
        for (var k = 0; k < OptionCallsPerMinute && DateTimeOffset.UtcNow < deadline; k++)
        {
            if (_optionCursor >= near.Length) _optionCursor = 0;
            var part = near.Skip(_optionCursor).Take(QuotesPerCall).ToDictionary(o => o.Token);
            _optionCursor += QuotesPerCall;
            var got = await QuoteAsync(new Dictionary<string, IReadOnlyList<string>> { ["NFO"] = part.Keys.ToArray() }, ct);
            var rows = got.Where(q => part.ContainsKey(q.SymbolToken))
                .Select(q => new FlowOptionSnapshot(part[q.SymbolToken], q)).ToList();
            await repo.InsertOptionSnapshotsAsync(DateTimeOffset.UtcNow, rows, ct);
            n += rows.Count;
        }
        return n;
    }

    private async Task<IReadOnlyList<AngelQuote>> QuoteAsync(
        Dictionary<string, IReadOnlyList<string>> ask, CancellationToken ct)
    {
        try
        {
            return await _angel.GetQuotesAsync(QuoteModes.Full, ask, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Order flow quotes: {Message}", ex.Message);
            return [];
        }
    }

    public static bool TradedToday(string rawJson, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var today = DateOnly.FromDateTime(now.ToOffset(Ist).DateTime);
        foreach (var name in new[] { "exchTradeTime", "exchFeedTime" })
            if (doc.RootElement.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
                && DateTime.TryParse(p.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                return DateOnly.FromDateTime(t) == today;
        return false;
    }

    private static (long? Buy, long? Sell, string? Depth) Book(string rawJson)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var r = doc.RootElement;
        long? Num(string n) => r.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number
                               && p.TryGetInt64(out var v) ? v : null;
        return (Num("totBuyQuan"), Num("totSellQuan"), r.TryGetProperty("depth", out var d) ? d.GetRawText() : null);
    }
}
