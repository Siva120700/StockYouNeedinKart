using System.Data.Common;
using Dapper;
using StockYouNeed.Application.Abstractions;
using StockYouNeed.Application.Crypto;

namespace StockYouNeed.Infrastructure.Persistence;

public sealed class CryptoRepository(IDbConnectionFactory db) : ICryptoRepository
{
    private const long LockKey = 5_037_001;

    private const string PositionCols = """
        id, signal_id AS SignalId, strategy, leverage, symbol, side, entry_time AS EntryTime, entry, stop, target, notional,
        margin, hold_until AS HoldUntil, last_price AS LastPrice, exit_time AS ExitTime, exit, exit_reason AS ExitReason, pnl
        """;

    private sealed class PosRow
    {
        public long Id { get; set; }
        public long? SignalId { get; set; }
        public string Strategy { get; set; } = "";
        public int Leverage { get; set; }
        public string Symbol { get; set; } = "";
        public string Side { get; set; } = "";
        public DateTime EntryTime { get; set; }
        public decimal Entry { get; set; }
        public decimal Stop { get; set; }
        public decimal Target { get; set; }
        public decimal Notional { get; set; }
        public decimal Margin { get; set; }
        public DateTime HoldUntil { get; set; }
        public decimal? LastPrice { get; set; }
        public DateTime? ExitTime { get; set; }
        public decimal? Exit { get; set; }
        public string? ExitReason { get; set; }
        public decimal? Pnl { get; set; }
    }

    private sealed class SigRow
    {
        public long Id { get; set; }
        public string Strategy { get; set; } = "";
        public string Symbol { get; set; } = "";
        public string Side { get; set; } = "";
        public DateTime SignalTime { get; set; }
        public DateOnly UtcDay { get; set; }
        public decimal Level { get; set; }
        public decimal Price { get; set; }
        public decimal? Stop { get; set; }
        public decimal? Target { get; set; }
        public bool? OiOk { get; set; }
        public bool? AggressionOk { get; set; }
        public bool? VolumeOk { get; set; }
        public decimal? BuyShare { get; set; }
        public bool? Passed { get; set; }
        public string Verdict { get; set; } = "";
    }

    private static DateTimeOffset Utc(DateTime t) => new(DateTime.SpecifyKind(t.ToUniversalTime(), DateTimeKind.Utc));

    private sealed class Held(DbConnection conn) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await conn.ExecuteAsync("SELECT pg_advisory_unlock(@LockKey)", new { LockKey }); }
            finally { await conn.DisposeAsync(); }
        }
    }

    public async Task<IAsyncDisposable?> TryLockAsync(CancellationToken ct)
    {
        var conn = (DbConnection)db.CreateConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        if (await conn.ExecuteScalarAsync<bool>("SELECT pg_try_advisory_lock(@LockKey)", new { LockKey })) return new Held(conn);
        await conn.DisposeAsync();
        return null;
    }

    public async Task<long?> TryInsertSignalAsync(CryptoSignalRow s, CancellationToken ct)
    {
        using var conn = db.CreateConnection();
        return await conn.ExecuteScalarAsync<long?>(new CommandDefinition("""
            INSERT INTO crypto_signals (strategy, symbol, side, signal_time, utc_day, level, price, stop, target, oi_ok,
                aggression_ok, volume_ok, buy_share, passed, verdict)
            VALUES (@Strategy, @Symbol, @Side, @SignalTime, @UtcDay, @Level, @Price, @Stop, @Target, @OiOk, @AggressionOk,
                @VolumeOk, @BuyShare, @Passed, @Verdict)
            ON CONFLICT (strategy, symbol, side, utc_day, level) DO NOTHING RETURNING id
            """, new { s.Strategy, s.Symbol, s.Side, s.SignalTime, UtcDay = s.UtcDay.ToDateTime(TimeOnly.MinValue), s.Level, s.Price,
                s.Stop, s.Target, s.OiOk, s.AggressionOk, s.VolumeOk, s.BuyShare, s.Passed, s.Verdict }, cancellationToken: ct));
    }

    public async Task UpdateVerdictAsync(long id, string verdict, CancellationToken ct)
    {
        using var conn = db.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition("UPDATE crypto_signals SET verdict = @verdict WHERE id = @id", new { id, verdict }, cancellationToken: ct));
    }

    public async Task<List<CryptoPositionRow>> PositionsAsync(string? strategy, bool openOnly, CancellationToken ct)
    {
        using var conn = db.CreateConnection();
        return (await conn.QueryAsync<PosRow>(new CommandDefinition($"""
            SELECT {PositionCols} FROM crypto_positions
            WHERE (@strategy::text IS NULL OR strategy = @strategy) AND (NOT @openOnly OR exit_time IS NULL)
            ORDER BY entry_time
            """, new { strategy, openOnly }, cancellationToken: ct)))
            .Select(r => new CryptoPositionRow(r.Id, r.SignalId, r.Strategy, r.Leverage, r.Symbol, r.Side, Utc(r.EntryTime), r.Entry, r.Stop,
                r.Target, r.Notional, r.Margin, Utc(r.HoldUntil), r.LastPrice, r.ExitTime is DateTime x ? Utc(x) : null, r.Exit, r.ExitReason, r.Pnl))
            .ToList();
    }

    public async Task InsertPositionAsync(CryptoPositionRow p, CancellationToken ct)
    {
        using var conn = db.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO crypto_positions (signal_id, strategy, leverage, symbol, side, entry_time, entry, stop, target, notional,
                margin, hold_until, last_price)
            VALUES (@SignalId, @Strategy, @Leverage, @Symbol, @Side, @EntryTime, @Entry, @Stop, @Target, @Notional, @Margin,
                @HoldUntil, @LastPrice)
            """, p, cancellationToken: ct));
    }

    public async Task UpdatePositionAsync(long id, decimal last, DateTimeOffset? exitTime, decimal? exit, string? reason, decimal? pnl, CancellationToken ct)
    {
        using var conn = db.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE crypto_positions SET last_price = @last, exit_time = @exitTime, exit = @exit, exit_reason = @reason, pnl = @pnl
            WHERE id = @id AND exit_time IS NULL
            """, new { id, last, exitTime, exit, reason, pnl }, cancellationToken: ct));
    }

    public async Task<List<CryptoSignalRow>> SignalsAsync(string strategy, int limit, CancellationToken ct)
    {
        using var conn = db.CreateConnection();
        return (await conn.QueryAsync<SigRow>(new CommandDefinition("""
            SELECT id, strategy, symbol, side, signal_time AS SignalTime, utc_day AS UtcDay, level, price, stop, target,
                oi_ok AS OiOk, aggression_ok AS AggressionOk, volume_ok AS VolumeOk, buy_share AS BuyShare, passed, verdict
            FROM crypto_signals WHERE strategy = @strategy ORDER BY signal_time DESC LIMIT @limit
            """, new { strategy, limit }, cancellationToken: ct)))
            .Select(r => new CryptoSignalRow(r.Id, r.Strategy, r.Symbol, r.Side, Utc(r.SignalTime), r.UtcDay, r.Level,
                r.Price, r.Stop, r.Target, r.OiOk, r.AggressionOk, r.VolumeOk, r.BuyShare, r.Passed, r.Verdict))
            .ToList();
    }
}
