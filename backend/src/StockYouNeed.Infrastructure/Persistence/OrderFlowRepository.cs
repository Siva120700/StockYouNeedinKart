using System.Data.Common;
using Dapper;
using StockYouNeed.Application.Abstractions;
using StockYouNeed.Application.OrderFlow;

namespace StockYouNeed.Infrastructure.Persistence;

public sealed class OrderFlowRepository : IOrderFlowRepository
{
    private const long LockKey = 5_035_001;
    private readonly IDbConnectionFactory _db;

    public OrderFlowRepository(IDbConnectionFactory db) => _db = db;

    private sealed class Held(DbConnection conn) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // Pooled connections can keep session locks, so release explicitly.
            try { await conn.ExecuteAsync("SELECT pg_advisory_unlock(@LockKey)", new { LockKey }); }
            finally { await conn.DisposeAsync(); }
        }
    }

    public async Task<IAsyncDisposable?> TryLockAsync(CancellationToken ct = default)
    {
        var conn = (DbConnection)_db.CreateConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        if (await conn.ExecuteScalarAsync<bool>("SELECT pg_try_advisory_lock(@LockKey)", new { LockKey }))
            return new Held(conn);
        await conn.DisposeAsync();
        return null;
    }

    public async Task<IReadOnlyDictionary<Guid, string>> SectorsAsync(CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        return (await conn.QueryAsync<(Guid Id, string Sector)>(new CommandDefinition("""
            SELECT e.id, s.symbol FROM instruments e JOIN instruments s ON s.id = e.sector_instrument_id
            WHERE e.kind = 'equity' AND e.is_active
            """, cancellationToken: ct))).ToDictionary(x => x.Id, x => x.Sector);
    }

    public async Task<IReadOnlyList<FlowContract>> FuturesAsync(DateOnly today, CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        return (await conn.QueryAsync<(Guid Id, string Symbol, string Token, string Expiry, int Lot)>(new CommandDefinition("""
            SELECT n.underlying_instrument_id, n.app_symbol, n.symbol_token, n.expiry::text, n.lot_size
            FROM nfo_contracts n JOIN instruments i ON i.id = n.underlying_instrument_id
            WHERE n.kind = 'future' AND i.kind = 'equity' AND i.is_active AND n.expiry >= CAST(@today AS date)
            ORDER BY n.expiry
            """, new { today = today.ToString("yyyy-MM-dd") }, cancellationToken: ct)))
            .Select(x => new FlowContract(x.Id, x.Symbol, x.Token, DateOnly.Parse(x.Expiry), x.Lot)).ToList();
    }

    public async Task<IReadOnlyList<FlowOption>> NearestOptionsAsync(DateOnly today, CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        return (await conn.QueryAsync<(Guid Id, string Token, string Expiry, string Type, decimal Strike)>(new CommandDefinition("""
            WITH near AS (
              SELECT underlying_instrument_id AS id, min(expiry) AS expiry FROM nfo_contracts
              WHERE kind = 'option' AND expiry >= CAST(@today AS date) GROUP BY 1
            )
            SELECT n.underlying_instrument_id, n.symbol_token, n.expiry::text, n.option_type, n.strike
            FROM nfo_contracts n JOIN near ON near.id = n.underlying_instrument_id AND near.expiry = n.expiry
            JOIN instruments i ON i.id = n.underlying_instrument_id
            WHERE n.kind = 'option' AND i.kind = 'equity' AND i.is_active AND n.strike IS NOT NULL
            """, new { today = today.ToString("yyyy-MM-dd") }, cancellationToken: ct)))
            .Select(x => new FlowOption(x.Id, x.Token, DateOnly.Parse(x.Expiry), x.Type, x.Strike)).ToList();
    }

    public async Task<DateTimeOffset?> ContractsUpdatedAtAsync(CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        // Oldest, not newest: quoting one contract bumps its own updated_at.
        var t = await conn.ExecuteScalarAsync<DateTime?>(new CommandDefinition("""
            SELECT min(n.updated_at) FROM nfo_contracts n JOIN instruments i ON i.id = n.underlying_instrument_id
            WHERE n.kind = 'future' AND i.kind = 'equity' HAVING count(*) > 300
            """, cancellationToken: ct));
        return t is DateTime d ? new DateTimeOffset(d.ToUniversalTime(), TimeSpan.Zero) : null;
    }

    public async Task InsertSnapshotsAsync(IReadOnlyList<FlowSnapshot> rows, CancellationToken ct = default)
    {
        if (rows.Count == 0) return;
        using var conn = _db.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO order_flow_snapshots (instrument_id, snap_time, symbol_token, expiry, spot, ltp, volume, oi,
              bid, ask, tot_buy_qty, tot_sell_qty, depth)
            SELECT a, t, k, CAST(e AS date), s, l, v, o, b, x, tb, ts, CAST(d AS jsonb)
            FROM unnest(@a, @t, @k, @e, @s, @l, @v, @o, @b, @x, @tb, @ts, @d) AS u(a, t, k, e, s, l, v, o, b, x, tb, ts, d)
            ON CONFLICT DO NOTHING
            """, new
        {
            a = rows.Select(r => r.InstrumentId).ToArray(), t = rows.Select(r => r.Sample.Time.UtcDateTime).ToArray(),
            k = rows.Select(r => r.Token).ToArray(), e = rows.Select(r => r.Expiry.ToString("yyyy-MM-dd")).ToArray(),
            s = rows.Select(r => r.Sample.Spot).ToArray(), l = rows.Select(r => r.Sample.Ltp).ToArray(),
            v = rows.Select(r => r.Sample.Volume).ToArray(), o = rows.Select(r => r.Sample.Oi).ToArray(),
            b = rows.Select(r => r.Sample.Bid).ToArray(), x = rows.Select(r => r.Sample.Ask).ToArray(),
            tb = rows.Select(r => r.TotBuy).ToArray(), ts = rows.Select(r => r.TotSell).ToArray(),
            d = rows.Select(r => r.Depth).ToArray()
        }, cancellationToken: ct));
    }

    public async Task InsertOptionSnapshotsAsync(
        DateTimeOffset time, IReadOnlyList<FlowOptionSnapshot> rows, CancellationToken ct = default)
    {
        if (rows.Count == 0) return;
        using var conn = _db.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO option_oi_snapshots (symbol_token, snap_time, instrument_id, expiry, option_type, strike,
              ltp, volume, oi, bid, ask)
            SELECT k, @t, a, CAST(e AS date), y, s, l, v, o, b, x
            FROM unnest(@k, @a, @e, @y, @s, @l, @v, @o, @b, @x) AS u(k, a, e, y, s, l, v, o, b, x)
            ON CONFLICT DO NOTHING
            """, new
        {
            t = time.UtcDateTime, k = rows.Select(r => r.Contract.Token).ToArray(),
            a = rows.Select(r => r.Contract.InstrumentId).ToArray(),
            e = rows.Select(r => r.Contract.Expiry.ToString("yyyy-MM-dd")).ToArray(),
            y = rows.Select(r => r.Contract.OptionType).ToArray(), s = rows.Select(r => r.Contract.Strike).ToArray(),
            l = rows.Select(r => r.Quote.Ltp).ToArray(), v = rows.Select(r => r.Quote.TradeVolume).ToArray(),
            o = rows.Select(r => r.Quote.OpenInterest).ToArray(), b = rows.Select(r => r.Quote.BestBid).ToArray(),
            x = rows.Select(r => r.Quote.BestAsk).ToArray()
        }, cancellationToken: ct));
    }

    public async Task<decimal?> NormalVolumeAsync(Guid instrumentId, DateTimeOffset now, CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        // Per day and contract, so a roll never mixes two cumulative counters.
        return await conn.ExecuteScalarAsync<decimal?>(new CommandDefinition("""
            SELECT avg(v) FROM (
              SELECT max(s.volume) - min(s.volume) AS v
              FROM generate_series(1, 28) AS g(n)
              JOIN order_flow_snapshots s ON s.instrument_id = @instrumentId
                AND s.snap_time >= @now - make_interval(days => g.n, mins => @w)
                AND s.snap_time <= @now - make_interval(days => g.n)
              GROUP BY g.n, s.symbol_token HAVING count(*) >= @w - 5
            ) d HAVING count(*) >= 5
            """, new { instrumentId, now = now.UtcDateTime, w = FlowRules.WindowMinutes }, cancellationToken: ct));
    }

    private static object Args(FlowCandidate c) => new
    {
        c.Id, c.Strategy, Version = FlowRules.Version, Date = c.TradeDate.ToString("yyyy-MM-dd"), c.InstrumentId, c.Symbol, c.Side,
        c.Sector, c.SectorScore, c.SymbolToken, Expiry = c.Expiry.ToString("yyyy-MM-dd"), c.LotSize,
        EntryTime = c.EntryTime.UtcDateTime, c.Entry, c.Basis, c.InitialStop, c.Stop, c.Target, c.Checks.Oi,
        c.Checks.Aggression, c.Checks.Volume, SectorOk = c.Checks.Sector, c.Checks.Passed,
        ExitTime = c.ExitTime?.UtcDateTime, c.Exit, c.ExitReason, c.NetPct, c.InWallet, c.Lots, c.Margin, c.LastPrice, c.Pnl
    };

    public async Task<bool> InsertCandidateAsync(FlowCandidate c, CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        return await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO order_flow_candidates (id, strategy, rules_version, trade_date, instrument_id, symbol, side, sector,
              sector_score, symbol_token, expiry, lot_size, entry_time, entry, basis, initial_stop, stop, target,
              oi_ok, aggression_ok, volume_ok, sector_ok, passed)
            VALUES (@Id, @Strategy, @Version, CAST(@Date AS date), @InstrumentId, @Symbol, @Side, @Sector, @SectorScore,
              @SymbolToken, CAST(@Expiry AS date), @LotSize, @EntryTime, @Entry, @Basis, @InitialStop, @Stop, @Target,
              @Oi, @Aggression, @Volume, @SectorOk, @Passed)
            ON CONFLICT DO NOTHING
            """, Args(c), cancellationToken: ct)) == 1;
    }

    public async Task UpdateCandidateAsync(FlowCandidate c, CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE order_flow_candidates SET stop = @Stop, exit_time = CAST(@ExitTime AS timestamptz), exit = @Exit,
              exit_reason = @ExitReason, net_pct = @NetPct, in_wallet = @InWallet, lots = @Lots, margin = @Margin,
              last_price = @LastPrice, pnl = @Pnl WHERE id = @Id
            """, Args(c), cancellationToken: ct));
    }

    public async Task<IReadOnlyList<FlowCandidate>> OpenCandidatesAsync(CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        return (await conn.QueryAsync<FlowCandidate>(new CommandDefinition("""
            SELECT id AS Id, trade_date AS TradeDate, instrument_id AS InstrumentId, symbol AS Symbol, strategy AS Strategy, side AS Side,
              sector AS Sector, sector_score AS SectorScore, symbol_token AS SymbolToken, expiry AS Expiry,
              lot_size AS LotSize, entry AS Entry, basis AS Basis,
              initial_stop AS InitialStop, stop AS Stop, target AS Target, in_wallet AS InWallet, lots AS Lots,
              margin AS Margin, last_price AS LastPrice, pnl AS Pnl
            FROM order_flow_candidates WHERE exit_time IS NULL
            """, cancellationToken: ct))).ToList();
    }

    private const string FamilySql = "CASE WHEN strategy LIKE 'smc\\_%' THEN 'smc' ELSE strategy END";

    public async Task<IReadOnlyDictionary<string, WalletTotals>> WalletTotalsAsync(DateOnly today, CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        var rows = await conn.QueryAsync<(string F, decimal R, decimal T, int O, int C)>(new CommandDefinition($"""
            SELECT {FamilySql},
              coalesce(sum(pnl) FILTER (WHERE exit_time IS NOT NULL), 0),
              coalesce(sum(pnl) FILTER (WHERE exit_time IS NOT NULL AND (exit_time AT TIME ZONE 'Asia/Kolkata')::date = CAST(@d AS date)), 0),
              count(*) FILTER (WHERE trade_date = CAST(@d AS date))::int,
              count(*) FILTER (WHERE exit_time IS NOT NULL AND (exit_time AT TIME ZONE 'Asia/Kolkata')::date = CAST(@d AS date))::int
            FROM order_flow_candidates WHERE in_wallet GROUP BY 1
            """, new { d = today.ToString("yyyy-MM-dd") }, cancellationToken: ct));
        return rows.ToDictionary(r => r.F, r => new WalletTotals(r.R, r.T, r.O, r.C));
    }

    public async Task UpsertWalletDayAsync(string family, WalletDay d, CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO strategy_wallet_days (family, trade_date, equity, cash, margin_used, realized_today, realized,
              unrealized, open_positions, opened, closed)
            VALUES (@family, CAST(@date AS date), @Equity, @Cash, @MarginUsed, @RealizedToday, @Realized, @Unrealized,
              @OpenPositions, @Opened, @Closed)
            ON CONFLICT (family, trade_date) DO UPDATE SET equity = EXCLUDED.equity, cash = EXCLUDED.cash,
              margin_used = EXCLUDED.margin_used, realized_today = EXCLUDED.realized_today, realized = EXCLUDED.realized,
              unrealized = EXCLUDED.unrealized, open_positions = EXCLUDED.open_positions, opened = EXCLUDED.opened,
              closed = EXCLUDED.closed, updated_at = now()
            """, new { family, date = d.Date.ToString("yyyy-MM-dd"), d.Equity, d.Cash, d.MarginUsed, d.RealizedToday,
            d.Realized, d.Unrealized, d.OpenPositions, d.Opened, d.Closed }, cancellationToken: ct));
    }

    private sealed record PosRow(string Strategy, string Symbol, string Side, string Sector, DateTime EntryTime, decimal Entry,
        decimal Stop, decimal Target, int? Lots, int LotSize, decimal? Margin, decimal? LastPrice, decimal? Pnl,
        DateTime? ExitTime, decimal? Exit, string? ExitReason, bool? Passed, bool InWallet, string TradeDate,
        bool? OiOk, bool? AggressionOk, bool? VolumeOk, bool? SectorOk, decimal? NetPct, int RulesVersion);

    public async Task<IReadOnlyList<StrategyWalletView>> WalletViewsAsync(CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        var days = (await conn.QueryAsync<(string F, string D, decimal E, decimal C, decimal M, decimal Rt, decimal R, decimal U, int Op, int O, int Cl)>(
            new CommandDefinition("""
                SELECT family, trade_date::text, equity, cash, margin_used, realized_today, realized, unrealized,
                  open_positions, opened, closed FROM strategy_wallet_days ORDER BY trade_date
                """, cancellationToken: ct))).ToList();
        var rows = (await conn.QueryAsync<PosRow>(new CommandDefinition($"""
            SELECT strategy AS Strategy, symbol AS Symbol, side AS Side, sector AS Sector, entry_time AS EntryTime,
              entry AS Entry, stop AS Stop, target AS Target, lots AS Lots, lot_size AS LotSize, margin AS Margin,
              last_price AS LastPrice, pnl AS Pnl, exit_time AS ExitTime, exit AS Exit, exit_reason AS ExitReason,
              passed AS Passed, in_wallet AS InWallet, trade_date::text AS TradeDate, oi_ok AS OiOk,
              aggression_ok AS AggressionOk, volume_ok AS VolumeOk, sector_ok AS SectorOk, net_pct AS NetPct,
              rules_version AS RulesVersion
            FROM order_flow_candidates ORDER BY entry_time DESC
            """, cancellationToken: ct))).ToList();
        var today = days.Count > 0 ? days[^1].D : "";
        WalletPosition Pos(PosRow r) => new(r.Strategy, r.Symbol, r.Side, r.Sector,
            new DateTimeOffset(DateTime.SpecifyKind(r.EntryTime.ToUniversalTime(), DateTimeKind.Utc)), r.Entry, r.Stop, r.Target,
            r.Lots ?? 0, r.LotSize, r.Margin ?? 0, r.LastPrice, r.ExitTime is null ? r.Pnl : null,
            r.ExitTime is DateTime x ? new DateTimeOffset(DateTime.SpecifyKind(x.ToUniversalTime(), DateTimeKind.Utc)) : null,
            r.Exit, r.ExitReason, r.ExitTime is null ? null : r.Pnl, r.Passed, r.OiOk, r.AggressionOk, r.VolumeOk, r.SectorOk,
            r.NetPct, r.RulesVersion);
        var result = new List<StrategyWalletView>();
        foreach (var f in WalletRules.Families)
        {
            var dd = days.Where(x => x.F == f).Select(x => new WalletDay(DateOnly.Parse(x.D), x.E, x.C, x.M, x.Rt, x.R, x.U, x.Op, x.O, x.Cl)).ToList();
            var mine = rows.Where(r => WalletRules.Family(r.Strategy) == f).ToList();
            var wallet = mine.Where(r => r.InWallet).ToList();
            var closed = wallet.Where(r => r.ExitTime is not null).ToList();
            decimal peak = WalletRules.Capital, dd_ = 0;
            foreach (var x in dd) { peak = Math.Max(peak, x.Equity); dd_ = Math.Max(dd_, (peak - x.Equity) / peak * 100m); }
            var last = dd.LastOrDefault();
            var equity = last?.Equity ?? WalletRules.Capital;
            result.Add(new StrategyWalletView(f, WalletRules.Capital, dd.FirstOrDefault()?.Date, equity, last?.Cash ?? equity,
                last?.MarginUsed ?? 0, last?.Realized ?? 0, last?.Unrealized ?? 0,
                Math.Round((equity / WalletRules.Capital - 1) * 100m, 2), Math.Round(dd_, 2),
                closed.Count(r => r.Pnl > 0), closed.Count(r => r.Pnl <= 0),
                new WalletSignals(mine.Count, mine.Count(r => r.Passed == true), mine.Count(r => r.Passed == false),
                    mine.Count(r => r.Passed is null), wallet.Count, mine.Count(r => r.Passed == true && !r.InWallet)),
                dd, wallet.Where(r => r.ExitTime is null).Select(Pos).ToList(), closed.Select(Pos).ToList(),
                mine.Where(r => r.TradeDate == today).Select(Pos).ToList()));
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<Guid, List<decimal>>> TodayHourClosesAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        using var conn = _db.CreateConnection();
        var ist = now.ToOffset(TimeSpan.FromHours(5.5));
        var open = new DateTimeOffset(ist.Date.AddHours(9).AddMinutes(15), TimeSpan.FromHours(5.5));
        var rows = await conn.QueryAsync<(Guid Id, decimal C)>(new CommandDefinition("""
            SELECT instrument_id, close FROM market_intraday_bars
            WHERE interval = '1h' AND bar_time >= @open AND bar_time + interval '1 hour' <= @now
            ORDER BY bar_time
            """, new { open = open.UtcDateTime, now = now.UtcDateTime }, cancellationToken: ct));
        return rows.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.Select(r => r.C).ToList());
    }

    public async Task<IReadOnlyList<ChartBar>> ChartBarsAsync(string symbol, string interval, CancellationToken ct = default)
    {
        // Each query returns bar start times in UTC; the +5:30 shift below makes the chart's clock read IST.
        var sql = interval switch
        {
            "1d" => """
                SELECT * FROM (
                  SELECT b.bar_time AS t, b.open, b.high, b.low, b.close, b.volume FROM paper_bars b
                  JOIN instruments i ON i.id = b.instrument_id
                  WHERE i.symbol = @symbol AND i.kind = 'equity' AND b.interval = '1d'
                  ORDER BY b.bar_time DESC LIMIT 180) x ORDER BY t
                """,
            "1h" => """
                SELECT * FROM (
                  SELECT b.bar_time AS t, b.open, b.high, b.low, b.close, b.volume FROM market_intraday_bars b
                  JOIN instruments i ON i.id = b.instrument_id
                  WHERE i.symbol = @symbol AND i.kind = 'equity' AND b.interval = '1h'
                  ORDER BY b.bar_time DESC LIMIT 200) x ORDER BY t
                """,
            "5m" => """
                WITH s AS (
                  SELECT f.snap_time, f.spot, f.volume, f.symbol_token FROM order_flow_snapshots f
                  JOIN instruments i ON i.id = f.instrument_id
                  WHERE i.symbol = @symbol AND f.spot IS NOT NULL
                    AND f.snap_time >= (SELECT date_trunc('day', max(snap_time) AT TIME ZONE 'Asia/Kolkata') AT TIME ZONE 'Asia/Kolkata'
                                        FROM order_flow_snapshots)
                    AND f.symbol_token = (SELECT symbol_token FROM order_flow_snapshots g WHERE g.instrument_id = f.instrument_id
                                          ORDER BY snap_time DESC LIMIT 1))
                SELECT to_timestamp(floor(extract(epoch FROM snap_time) / 300) * 300) AS t,
                  (array_agg(spot ORDER BY snap_time))[1] AS open, max(spot) AS high, min(spot) AS low,
                  (array_agg(spot ORDER BY snap_time DESC))[1] AS close,
                  greatest(max(volume) - min(volume), 0) AS volume
                FROM s GROUP BY 1 ORDER BY 1
                """,
            _ => throw new ArgumentException($"Unknown interval '{interval}'.")
        };
        using var conn = _db.CreateConnection();
        var rows = await conn.QueryAsync<(DateTime T, decimal O, decimal H, decimal L, decimal C, long V)>(
            new CommandDefinition(sql, new { symbol }, cancellationToken: ct));
        return rows.Select(r => new ChartBar(
            new DateTimeOffset(DateTime.SpecifyKind(r.T.ToUniversalTime(), DateTimeKind.Utc)).ToUnixTimeSeconds() + 19_800,
            r.O, r.H, r.L, r.C, r.V)).ToList();
    }
}
