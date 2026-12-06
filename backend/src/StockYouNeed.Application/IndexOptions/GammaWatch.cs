using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StockYouNeed.Application.Abstractions;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.IndexOptions;

/// <summary>An index whose expiry days are watched: where its level and its options are quoted.</summary>
public sealed record GammaIndex(string Name, string SpotExchange, string SpotToken, string OptionExchange);

public sealed record GammaEval(DateTimeOffset Time, DateOnly Expiry, GammaRead Read);

public sealed class GammaAlert
{
    public long Id { get; set; }
    public string IndexName { get; set; } = "NIFTY";
    public DateTimeOffset AlertTime { get; set; }
    public DateOnly Expiry { get; set; }
    public string Direction { get; set; } = "";
    public decimal WallStrike { get; set; }
    public int Score { get; set; }
    public string Checks { get; set; } = "";
    public decimal Spot { get; set; }
    public decimal OptionStrike { get; set; }
    public string OptionType { get; set; } = "";
    public decimal? OptionLtp { get; set; }
    public decimal? BestSpot { get; set; }
    public decimal? BestMovePct { get; set; }
    public decimal? OptionMaxLtp { get; set; }
    public decimal? OptionMultiple { get; set; }
    public bool Done { get; set; }
}

public sealed record GammaLatest(
    DateTimeOffset Time, DateOnly Expiry, decimal Spot, decimal? CallWall, decimal? PutWall, decimal? Pcr,
    int UpScore, int DownScore, string UpChecks, string DownChecks);

public sealed record GammaView(string IndexName, DateOnly? NextExpiry, bool ExpiryToday, int DaysRecorded, GammaLatest? Latest,
    IReadOnlyList<GammaAlert> Alerts);

public interface IGammaRepository
{
    Task SaveAsync(string index, GammaFrame frame, DateOnly expiry, GammaRead read, IReadOnlyDictionary<decimal, (long? Call, long? Put)> volumes, CancellationToken ct = default);
    Task<IReadOnlyList<GammaFrame>> FramesAsync(string index, DateOnly expiry, DateTimeOffset since, CancellationToken ct = default);
    Task<long> InsertAlertAsync(GammaAlert a, CancellationToken ct = default);
    Task UpdateAlertAsync(GammaAlert a, CancellationToken ct = default);
    Task<IReadOnlyList<GammaAlert>> OpenAlertsAsync(string index, CancellationToken ct = default);
    Task<GammaLatest?> LatestAsync(string index, CancellationToken ct = default);
    Task<IReadOnlyList<GammaAlert>> AlertsAsync(string index, int limit, CancellationToken ct = default);
    Task SaveExpiriesAsync(string index, IReadOnlyList<DateOnly> expiries, CancellationToken ct = default);
    Task<DateOnly?> NextExpiryAsync(string index, DateOnly from, CancellationToken ct = default);
    Task<int> DaysRecordedAsync(string index, CancellationToken ct = default);
}

/// <summary>
/// On each watched index's own expiry days it records the option chain around the money every minute for the whole
/// session (data for building expiry-day strategies later), scores the gamma-blast signs, and from 12:00 to 15:25
/// raises an alert when three or more agree. Each alert then records the best index move and the best price of the
/// out-of-the-money option over the next 30 minutes. It only reads quotes; nothing is traded.
/// </summary>
public sealed class GammaWatch(IServiceScopeFactory scopes, ILogger<GammaWatch> log)
{
    public static readonly IReadOnlyList<GammaIndex> Indices =
    [
        new("NIFTY", "NSE", "99926000", "NFO"),
        new("BANKNIFTY", "NSE", "99926009", "NFO"),
        new("SENSEX", "BSE", "99919000", "BFO"),
    ];
    public static readonly TimeOnly RecordFrom = new(9, 15);
    public static readonly TimeOnly RecordTo = new(15, 30);
    public static readonly TimeOnly AlertFrom = new(12, 0);
    public static readonly TimeOnly AlertTo = new(15, 25);
    public const int StrikesEachSide = 12;
    public static readonly TimeSpan FollowFor = TimeSpan.FromMinutes(30);
    /// <summary>A second alert the same way is only raised after this long.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    private const int QuotesPerCall = 50;

    private sealed record Contract(decimal Strike, bool Call, string Token, DateOnly Expiry);

    private sealed class State
    {
        public DateOnly? Day;
        public readonly List<GammaFrame> Frames = [];
        public readonly Dictionary<string, DateTimeOffset> LastAlert = [];
    }

    private DateOnly? _contractsDay;
    private Dictionary<string, List<Contract>> _contracts = [];
    private readonly Dictionary<string, State> _state = [];

    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    public static bool InSession(DateTimeOffset now)
    {
        var t = now.ToOffset(Ist);
        var c = TimeOnly.FromDateTime(t.DateTime);
        return t.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && c >= RecordFrom && c <= RecordTo;
    }

    public async Task TickAsync(CancellationToken ct = default)
    {
        var now = Clock();
        if (!InSession(now)) return;
        var today = DateOnly.FromDateTime(now.ToOffset(Ist).DateTime);
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var repo = sp.GetRequiredService<IGammaRepository>();
        var angel = sp.GetRequiredService<IAngelMarketDataClient>();

        if (_contractsDay != today) await LoadContractsAsync(angel, repo, today, ct);

        foreach (var index in Indices)
        {
            if (!_contracts.TryGetValue(index.Name, out var all) || all.Count == 0) continue;
            var expiry = all.Min(c => c.Expiry);
            if (expiry != today) continue;
            try { await TickIndexAsync(index, all.Where(c => c.Expiry == today).ToList(), now, today, angel, repo, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Gamma watch {Index}: {Message}", index.Name, ex.Message);
            }
        }
    }

    /// <summary>Loads today's contracts and expiry calendars now (at start-up), so the page knows the next expiries.</summary>
    public async Task PrepareAsync(CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(Clock().ToOffset(Ist).DateTime);
        if (_contractsDay == today) return;
        await using var scope = scopes.CreateAsyncScope();
        await LoadContractsAsync(scope.ServiceProvider.GetRequiredService<IAngelMarketDataClient>(),
            scope.ServiceProvider.GetRequiredService<IGammaRepository>(), today, ct);
    }

    /// <summary>Once a day: every watched index's option contracts from Angel's scrip master, and its expiry calendar.</summary>
    private async Task LoadContractsAsync(IAngelMarketDataClient angel, IGammaRepository repo, DateOnly today, CancellationToken ct)
    {
        var scrips = await angel.DownloadScripMasterAsync(ct);
        var map = new Dictionary<string, List<Contract>>();
        foreach (var index in Indices)
        {
            var list = new List<Contract>();
            foreach (var s in scrips)
            {
                if (!s.ExchSeg.Equals(index.OptionExchange, StringComparison.OrdinalIgnoreCase)
                    || !s.InstrumentType.Equals("OPTIDX", StringComparison.OrdinalIgnoreCase)
                    || !s.Name.Equals(index.Name, StringComparison.OrdinalIgnoreCase)) continue;
                if (!DateOnly.TryParseExact(s.Expiry, "ddMMMyyyy", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var exp) || exp < today) continue;
                if (!decimal.TryParse(s.Strike, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var raw) || raw <= 0) continue;
                var call = s.Symbol.EndsWith("CE", StringComparison.OrdinalIgnoreCase);
                if (!call && !s.Symbol.EndsWith("PE", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new Contract(raw / 100m, call, s.Token, exp));
            }
            map[index.Name] = list;
            var expiries = list.Select(c => c.Expiry).Distinct().Order().Take(8).ToList();
            await repo.SaveExpiriesAsync(index.Name, expiries, ct);
            log.LogInformation("Gamma watch {Index}: {Count} option contracts, next expiry {Expiry}", index.Name, list.Count,
                expiries.Count > 0 ? expiries[0].ToString("yyyy-MM-dd") : "none");
        }
        _contracts = map;
        _contractsDay = today;
    }

    private async Task TickIndexAsync(GammaIndex index, List<Contract> contracts, DateTimeOffset now, DateOnly today,
        IAngelMarketDataClient angel, IGammaRepository repo, CancellationToken ct)
    {
        if (!_state.TryGetValue(index.Name, out var st)) _state[index.Name] = st = new State();
        if (st.Day != today)
        {
            st.Day = today;
            st.Frames.Clear();
            st.LastAlert.Clear();
            // After a restart, carry on from the day's record.
            st.Frames.AddRange(await repo.FramesAsync(index.Name, today, now.AddHours(-7), ct));
        }

        var spotQuote = await angel.GetQuotesAsync(QuoteModes.Ltp,
            new Dictionary<string, IReadOnlyList<string>> { [index.SpotExchange] = [index.SpotToken] }, ct);
        var spot = spotQuote.FirstOrDefault()?.Ltp ?? 0m;
        if (spot <= 0) return;

        var strikes = contracts.Select(c => c.Strike).Distinct().Order().ToList();
        var below = strikes.Where(k => k <= spot).TakeLast(StrikesEachSide + 1);
        var above = strikes.Where(k => k > spot).Take(StrikesEachSide);
        var window = below.Concat(above).ToHashSet();
        var chosen = contracts.Where(c => window.Contains(c.Strike)).ToList();
        var quotes = new Dictionary<string, AngelQuote>();
        foreach (var part in chosen.Chunk(QuotesPerCall))
        {
            var got = await angel.GetQuotesAsync(QuoteModes.Full,
                new Dictionary<string, IReadOnlyList<string>> { [index.OptionExchange] = part.Select(c => c.Token).ToArray() }, ct);
            foreach (var q in got) quotes[q.SymbolToken] = q;
        }

        var ladder = new List<GammaStrike>();
        var volumes = new Dictionary<decimal, (long? Call, long? Put)>();
        foreach (var g in chosen.GroupBy(c => c.Strike).OrderBy(g => g.Key))
        {
            var ce = g.FirstOrDefault(c => c.Call) is { } c1 && quotes.TryGetValue(c1.Token, out var q1) ? q1 : null;
            var pe = g.FirstOrDefault(c => !c.Call) is { } c2 && quotes.TryGetValue(c2.Token, out var q2) ? q2 : null;
            if (ce is null && pe is null) continue;
            ladder.Add(new GammaStrike(g.Key, ce?.OpenInterest ?? 0, pe?.OpenInterest ?? 0, ce?.Ltp, pe?.Ltp));
            volumes[g.Key] = (ce?.TradeVolume, pe?.TradeVolume);
        }
        if (ladder.Count == 0) return;

        var frame = new GammaFrame(now, spot, ladder);
        st.Frames.Add(frame);
        var read = GammaRules.Read(st.Frames);
        if (read is null) return;
        await repo.SaveAsync(index.Name, frame, today, read, volumes, ct);

        var clock = TimeOnly.FromDateTime(now.ToOffset(Ist).DateTime);
        if (clock >= AlertFrom && clock <= AlertTo)
            foreach (var (dir, checks, wall, opt) in new[]
                     {
                         ("up", read.Up, read.CallWall, read.UpOption),
                         ("down", read.Down, read.PutWall, read.DownOption),
                     })
            {
                if (checks.Score < GammaRules.AlertScore || wall is null || opt is null) continue;
                if (st.LastAlert.TryGetValue(dir, out var last) && now - last < Quiet) continue;
                st.LastAlert[dir] = now;
                var call = dir == "up";
                var a = new GammaAlert
                {
                    IndexName = index.Name, AlertTime = now, Expiry = today, Direction = dir, WallStrike = wall.Value,
                    Score = checks.Score, Checks = checks.ToString(), Spot = spot, OptionStrike = opt.Value,
                    OptionType = call ? "CE" : "PE", OptionLtp = GammaRules.Ltp(frame, opt.Value, call), BestSpot = spot,
                    BestMovePct = 0, OptionMaxLtp = GammaRules.Ltp(frame, opt.Value, call),
                };
                a.Id = await repo.InsertAlertAsync(a, ct);
                log.LogInformation("Gamma setup {Index} {Dir} at {Spot}: wall {Wall}, score {Score}/5 ({Checks}); watch {Strike} {Type} @ {Ltp}",
                    index.Name, dir, spot, wall, checks.Score, checks, opt, a.OptionType, a.OptionLtp);
            }

        // Follow every open alert for 30 minutes: best index move its way and best price of its option.
        foreach (var a in await repo.OpenAlertsAsync(index.Name, ct))
        {
            var up = a.Direction == "up";
            var best = up ? Math.Max(a.BestSpot ?? spot, spot) : Math.Min(a.BestSpot ?? spot, spot);
            a.BestSpot = best;
            a.BestMovePct = Math.Round((best / a.Spot - 1) * 100m * (up ? 1 : -1), 3);
            if (GammaRules.Ltp(frame, a.OptionStrike, up) is decimal ltp)
            {
                a.OptionMaxLtp = Math.Max(a.OptionMaxLtp ?? ltp, ltp);
                if (a.OptionLtp is > 0) a.OptionMultiple = Math.Round(a.OptionMaxLtp.Value / a.OptionLtp.Value, 2);
            }
            a.Done = now - a.AlertTime >= FollowFor;
            await repo.UpdateAlertAsync(a, ct);
            if (a.Done)
                log.LogInformation("Gamma alert {Index} {Id} ({Dir}) after 30 min: best move {Move}%, option best x{Mult}",
                    index.Name, a.Id, a.Direction, a.BestMovePct, a.OptionMultiple);
        }
    }
}

/// <summary>Read side for the page.</summary>
public sealed class GammaQueryService(IGammaRepository repo)
{
    public async Task<GammaView> ViewAsync(string index, CancellationToken ct = default)
    {
        index = index.ToUpperInvariant();
        if (!GammaWatch.Indices.Any(i => i.Name == index)) throw new ArgumentException($"Unknown index '{index}'.");
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
        var next = await repo.NextExpiryAsync(index, today, ct);
        return new GammaView(index, next, next == today, await repo.DaysRecordedAsync(index, ct),
            await repo.LatestAsync(index, ct), await repo.AlertsAsync(index, 50, ct));
    }
}
