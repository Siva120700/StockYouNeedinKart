using Dapper;
using StockYouNeed.Application.Abstractions;
using StockYouNeed.Application.IndexOptions;

namespace StockYouNeed.Infrastructure.Persistence;

public sealed class GammaRepository(IDbConnectionFactory db) : IGammaRepository
{
    private static DateTimeOffset Utc(DateTime t) => new(DateTime.SpecifyKind(t.ToUniversalTime(), DateTimeKind.Utc));

    public async Task SaveAsync(string index, GammaFrame frame, DateOnly expiry, GammaRead read,
        IReadOnlyDictionary<decimal, (long? Call, long? Put)> volumes, CancellationToken ct = default)
    {
        using var conn = db.CreateConnection();
        var at = frame.Time.UtcDateTime;
        var exp = expiry.ToDateTime(TimeOnly.MinValue);
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO gamma_chain (index_name, snap_time, expiry, strike, call_oi, put_oi, call_ltp, put_ltp, call_volume, put_volume)
            VALUES (@index, @at, @exp, @Strike, @CallOi, @PutOi, @CallLtp, @PutLtp, @CallVolume, @PutVolume) ON CONFLICT DO NOTHING
            """, frame.Ladder.Select(s => new
        {
            index, at, exp, s.Strike, s.CallOi, s.PutOi, s.CallLtp, s.PutLtp,
            CallVolume = volumes.TryGetValue(s.Strike, out var v) ? v.Call : null,
            PutVolume = volumes.TryGetValue(s.Strike, out var w) ? w.Put : null,
        }), cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO gamma_evals (index_name, snap_time, expiry, spot, call_wall, put_wall, pcr, up_score, down_score, up_checks, down_checks)
            VALUES (@index, @at, @exp, @Spot, @CallWall, @PutWall, @Pcr, @Up, @Down, @UpChecks, @DownChecks) ON CONFLICT DO NOTHING
            """, new
        {
            index, at, exp, read.Spot, read.CallWall, read.PutWall, read.Pcr, Up = read.Up.Score, Down = read.Down.Score,
            UpChecks = read.Up.ToString(), DownChecks = read.Down.ToString(),
        }, cancellationToken: ct));
    }

    private sealed class ChainRow
    {
        public DateTime T { get; set; }
        public decimal Spot { get; set; }
        public decimal Strike { get; set; }
        public long CallOi { get; set; }
        public long PutOi { get; set; }
        public decimal? CallLtp { get; set; }
        public decimal? PutLtp { get; set; }
    }

    public async Task<IReadOnlyList<GammaFrame>> FramesAsync(string index, DateOnly expiry, DateTimeOffset since, CancellationToken ct = default)
    {
        using var conn = db.CreateConnection();
        var rows = await conn.QueryAsync<ChainRow>(new CommandDefinition("""
            SELECT c.snap_time AS T, e.spot AS Spot, c.strike AS Strike, c.call_oi AS CallOi, c.put_oi AS PutOi,
                   c.call_ltp AS CallLtp, c.put_ltp AS PutLtp
            FROM gamma_chain c JOIN gamma_evals e ON e.index_name = c.index_name AND e.snap_time = c.snap_time
            WHERE c.index_name = @index AND c.expiry = @exp AND c.snap_time >= @since ORDER BY c.snap_time, c.strike
            """, new { index, exp = expiry.ToDateTime(TimeOnly.MinValue), since = since.UtcDateTime }, cancellationToken: ct));
        return rows.GroupBy(r => r.T).Select(g => new GammaFrame(Utc(g.Key), g.First().Spot,
            g.Select(r => new GammaStrike(r.Strike, r.CallOi, r.PutOi, r.CallLtp, r.PutLtp)).ToList())).ToList();
    }

    private const string AlertCols = """
        id AS Id, index_name AS IndexName, alert_time AS AlertTime, expiry AS Expiry, direction AS Direction, wall_strike AS WallStrike,
        score AS Score, checks AS Checks, spot AS Spot, option_strike AS OptionStrike, option_type AS OptionType, option_ltp AS OptionLtp,
        best_spot AS BestSpot, best_move_pct AS BestMovePct, option_max_ltp AS OptionMaxLtp, option_multiple AS OptionMultiple, done AS Done
        """;

    private sealed class AlertRow
    {
        public long Id { get; set; }
        public string IndexName { get; set; } = "";
        public DateTime AlertTime { get; set; }
        public DateTime Expiry { get; set; }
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

        public GammaAlert ToAlert() => new()
        {
            Id = Id, IndexName = IndexName, AlertTime = Utc(AlertTime), Expiry = DateOnly.FromDateTime(Expiry), Direction = Direction,
            WallStrike = WallStrike, Score = Score, Checks = Checks, Spot = Spot, OptionStrike = OptionStrike, OptionType = OptionType,
            OptionLtp = OptionLtp, BestSpot = BestSpot, BestMovePct = BestMovePct, OptionMaxLtp = OptionMaxLtp,
            OptionMultiple = OptionMultiple, Done = Done,
        };
    }

    public async Task<long> InsertAlertAsync(GammaAlert a, CancellationToken ct = default)
    {
        using var conn = db.CreateConnection();
        return await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO gamma_alerts (index_name, alert_time, expiry, direction, wall_strike, score, checks, spot, option_strike,
              option_type, option_ltp, best_spot, best_move_pct, option_max_ltp, option_multiple)
            VALUES (@IndexName, @AlertTime, @Expiry, @Direction, @WallStrike, @Score, @Checks, @Spot, @OptionStrike,
              @OptionType, @OptionLtp, @BestSpot, @BestMovePct, @OptionMaxLtp, @OptionMultiple) RETURNING id
            """, new
        {
            a.IndexName, AlertTime = a.AlertTime.UtcDateTime, Expiry = a.Expiry.ToDateTime(TimeOnly.MinValue), a.Direction,
            a.WallStrike, a.Score, a.Checks, a.Spot, a.OptionStrike, a.OptionType, a.OptionLtp, a.BestSpot, a.BestMovePct,
            a.OptionMaxLtp, a.OptionMultiple,
        }, cancellationToken: ct));
    }

    public async Task UpdateAlertAsync(GammaAlert a, CancellationToken ct = default)
    {
        using var conn = db.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE gamma_alerts SET best_spot = @BestSpot, best_move_pct = @BestMovePct, option_max_ltp = @OptionMaxLtp,
              option_multiple = @OptionMultiple, done = @Done WHERE id = @Id
            """, new { a.Id, a.BestSpot, a.BestMovePct, a.OptionMaxLtp, a.OptionMultiple, a.Done }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<GammaAlert>> OpenAlertsAsync(string index, CancellationToken ct = default)
    {
        using var conn = db.CreateConnection();
        return (await conn.QueryAsync<AlertRow>(new CommandDefinition(
            $"SELECT {AlertCols} FROM gamma_alerts WHERE index_name = @index AND NOT done ORDER BY alert_time",
            new { index }, cancellationToken: ct))).Select(r => r.ToAlert()).ToList();
    }

    public async Task<IReadOnlyList<GammaAlert>> AlertsAsync(string index, int limit, CancellationToken ct = default)
    {
        using var conn = db.CreateConnection();
        return (await conn.QueryAsync<AlertRow>(new CommandDefinition(
            $"SELECT {AlertCols} FROM gamma_alerts WHERE index_name = @index ORDER BY alert_time DESC LIMIT @limit",
            new { index, limit }, cancellationToken: ct))).Select(r => r.ToAlert()).ToList();
    }

    private sealed class EvalRow
    {
        public DateTime T { get; set; }
        public DateTime Expiry { get; set; }
        public decimal Spot { get; set; }
        public decimal? CallWall { get; set; }
        public decimal? PutWall { get; set; }
        public decimal? Pcr { get; set; }
        public int UpScore { get; set; }
        public int DownScore { get; set; }
        public string UpChecks { get; set; } = "";
        public string DownChecks { get; set; } = "";
    }

    public async Task<GammaLatest?> LatestAsync(string index, CancellationToken ct = default)
    {
        using var conn = db.CreateConnection();
        var r = await conn.QueryFirstOrDefaultAsync<EvalRow>(new CommandDefinition("""
            SELECT snap_time AS T, expiry AS Expiry, spot AS Spot, call_wall AS CallWall, put_wall AS PutWall, pcr AS Pcr,
                   up_score AS UpScore, down_score AS DownScore, up_checks AS UpChecks, down_checks AS DownChecks
            FROM gamma_evals WHERE index_name = @index ORDER BY snap_time DESC LIMIT 1
            """, new { index }, cancellationToken: ct));
        return r is null ? null : new GammaLatest(Utc(r.T), DateOnly.FromDateTime(r.Expiry), r.Spot, r.CallWall, r.PutWall, r.Pcr,
            r.UpScore, r.DownScore, r.UpChecks, r.DownChecks);
    }

    public async Task SaveExpiriesAsync(string index, IReadOnlyList<DateOnly> expiries, CancellationToken ct = default)
    {
        using var conn = db.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO gamma_expiries (index_name, expiry) VALUES (@index, @exp)
            ON CONFLICT (index_name, expiry) DO UPDATE SET updated_at = now()
            """, expiries.Select(e => new { index, exp = e.ToDateTime(TimeOnly.MinValue) }), cancellationToken: ct));
    }

    public async Task<DateOnly?> NextExpiryAsync(string index, DateOnly from, CancellationToken ct = default)
    {
        using var conn = db.CreateConnection();
        var d = await conn.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
            "SELECT min(expiry)::timestamp FROM gamma_expiries WHERE index_name = @index AND expiry >= @from",
            new { index, from = from.ToDateTime(TimeOnly.MinValue) }, cancellationToken: ct));
        return d is null ? null : DateOnly.FromDateTime(d.Value);
    }

    public async Task<int> DaysRecordedAsync(string index, CancellationToken ct = default)
    {
        using var conn = db.CreateConnection();
        return await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT count(DISTINCT expiry) FROM gamma_evals WHERE index_name = @index", new { index }, cancellationToken: ct));
    }
}
