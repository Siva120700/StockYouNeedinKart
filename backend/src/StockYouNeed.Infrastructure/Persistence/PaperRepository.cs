using System.Text.Json;
using Dapper;
using StockYouNeed.Application.Abstractions;
using StockYouNeed.Application.Paper;
using StockYouNeed.Domain;

namespace StockYouNeed.Infrastructure.Persistence;

public sealed class PaperRepository : IPaperRepository
{
    private readonly IDbConnectionFactory _db;

    public PaperRepository(IDbConnectionFactory db) => _db = db;

    public async Task UpsertBarsAsync(
        Guid instrumentId, string interval, IReadOnlyList<AngelCandle> candles, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO paper_bars (instrument_id, interval, bar_time, open, high, low, close, volume)
            SELECT @instrumentId, @interval, x.* FROM unnest(@t, @o, @h, @l, @c, @v) AS x
            ON CONFLICT (instrument_id, interval, bar_time) DO UPDATE SET
              open = EXCLUDED.open, high = EXCLUDED.high, low = EXCLUDED.low,
              close = EXCLUDED.close, volume = EXCLUDED.volume
            """;
        // Daily bars are keyed at UTC midnight of the trade date so a date never shifts with the time zone.
        var rows = candles
            .Where(c => c.Open > 0 && c.Low > 0)
            .Select(c => (T: c.TradeDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), C: c))
            .GroupBy(x => x.T).Select(g => g.Last()).ToList();
        if (rows.Count == 0) return;
        using var conn = _db.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition(sql, new
        {
            instrumentId,
            interval,
            t = rows.Select(r => r.T).ToArray(),
            o = rows.Select(r => r.C.Open).ToArray(),
            h = rows.Select(r => Math.Max(r.C.High, Math.Max(r.C.Open, r.C.Close))).ToArray(),
            l = rows.Select(r => Math.Min(r.C.Low, Math.Min(r.C.Open, r.C.Close))).ToArray(),
            c = rows.Select(r => r.C.Close).ToArray(),
            v = rows.Select(r => r.C.Volume).ToArray()
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyDictionary<Guid, DateTime>> LastBarTimesAsync(string interval, CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        var rows = await conn.QueryAsync<(Guid Id, DateTime T)>(new CommandDefinition(
            "SELECT instrument_id, max(bar_time) FROM paper_bars WHERE interval = @interval GROUP BY 1",
            new { interval }, cancellationToken: ct));
        return rows.ToDictionary(r => r.Id, r => r.T);
    }

    public async Task<PaperUniverse> LoadDailyAsync(CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        var inst = (await conn.QueryAsync<(Guid Id, string Symbol, string Kind, Guid? Sector)>(new CommandDefinition(
            "SELECT id, symbol, kind::text, sector_instrument_id FROM instruments WHERE is_active",
            cancellationToken: ct))).ToList();
        var bars = await conn.QueryAsync<(Guid Id, DateTime T, decimal O, decimal H, decimal L, decimal C, long V)>(
            new CommandDefinition(
                "SELECT instrument_id, bar_time, open, high, low, close, volume FROM paper_bars WHERE interval = '1d'",
                cancellationToken: ct));
        var by = bars.GroupBy(b => b.Id).ToDictionary(g => g.Key, g => g.Select(b => new MarketBarRow
        {
            InstrumentId = b.Id,
            TradeDate = DateOnly.FromDateTime(b.T.ToUniversalTime()),
            Open = b.O,
            High = b.H,
            Low = b.L,
            Close = b.C,
            Volume = b.V
        }).ToList());
        var series = inst.Where(i => by.ContainsKey(i.Id))
            .ToDictionary(i => i.Id, i => new PaperSeries(i.Id, i.Symbol, by[i.Id]));
        return new PaperUniverse
        {
            Stocks = inst.Where(i => i.Kind == "equity" && series.ContainsKey(i.Id)).Select(i => series[i.Id])
                .OrderBy(s => s.Symbol, StringComparer.Ordinal).ToList(),
            Nifty = inst.Where(i => i.Symbol == "NIFTY" && series.ContainsKey(i.Id)).Select(i => series[i.Id]).FirstOrDefault(),
            SectorOf = inst.Where(i => i.Sector is Guid g && series.ContainsKey(g))
                .ToDictionary(i => i.Id, i => series[i.Sector!.Value])
        };
    }

    public async Task<IReadOnlyList<PaperWallet>> GetWalletsAsync(Guid userId, CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        var rows = (await conn.QueryAsync<(string Strategy, string Start, string State)>(new CommandDefinition(
            "SELECT strategy, start_date::text, state::text FROM paper_wallets WHERE user_id = @userId ORDER BY strategy",
            new { userId }, cancellationToken: ct))).ToList();
        return rows.Select(r => new PaperWallet(r.Strategy, DateOnly.ParseExact(r.Start, "yyyy-MM-dd"),
            JsonSerializer.Deserialize<PaperState>(r.State)!)).ToList();
    }

    public async Task SaveWalletAsync(Guid userId, PaperWallet w, CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO paper_wallets (user_id, strategy, start_date, state)
            VALUES (@userId, @strategy, @start, CAST(@state AS jsonb))
            ON CONFLICT (user_id, strategy) DO UPDATE SET start_date = EXCLUDED.start_date,
              state = EXCLUDED.state, updated_at = now()
            """, new { userId, strategy = w.Strategy, start = w.StartDate, state = JsonSerializer.Serialize(w.State) },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Guid>> GetWalletUsersAsync(CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        return (await conn.QueryAsync<Guid>(new CommandDefinition(
            "SELECT DISTINCT user_id FROM paper_wallets", cancellationToken: ct))).ToList();
    }

    public async Task SaveBacktestAsync(Guid userId, PaperBacktestResult r, CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO paper_backtests (user_id, strategy, from_date, to_date, result)
            VALUES (@userId, @strategy, @from, @to, CAST(@json AS jsonb))
            """, new { userId, strategy = r.Strategy, from = r.From, to = r.To, json = JsonSerializer.Serialize(r) },
            cancellationToken: ct));
    }
}
