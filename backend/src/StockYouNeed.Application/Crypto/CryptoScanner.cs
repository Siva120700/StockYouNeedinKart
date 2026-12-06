using StockYouNeed.Domain;

namespace StockYouNeed.Application.Crypto;

public sealed record CryptoScanRow(
    string Symbol, string Side, string Setup, decimal Price, decimal Trigger, decimal DistancePct, string Status,
    decimal? Stop, decimal? Target, decimal? StopPct, decimal? RewardRisk, string? Note);

public sealed record CryptoScan(DateTimeOffset At, DateOnly BasedOn, int Coins, List<CryptoScanRow> Rows);

/// <summary>Read-only: today's setups for one strategy with the live price. Nothing is recorded or traded.</summary>
public sealed class CryptoScanner(ICryptoMarket market)
{
    public async Task<CryptoScan> ScanAsync(string strategy, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var dayStart = new DateTimeOffset(today.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeMilliseconds();
        var hourStart = now.ToUnixTimeMilliseconds() / 3_600_000 * 3_600_000;
        var coins = CryptoRules.CoinList.ToList();
        var book = await market.BookAsync(ct);
        var rows = new List<CryptoScanRow>();
        var gate = new SemaphoreSlim(8);
        var tasks = coins.Select(async c =>
        {
            await gate.WaitAsync(ct);
            try
            {
                // A retest strategy watches its parent's levels: breakout first, then the retest.
                var parent = strategy == CryptoRules.FreshRetest ? CryptoRules.FreshCross : strategy == CryptoRules.Cross15mRetest ? CryptoRules.Cross15m : strategy;
                // The 15-minute strategies take this hour's levels from the hourly candles; the rest use daily ones.
                var setups = parent == CryptoRules.Cross15m
                    ? CryptoRules.HourSetups(c, (await market.KlinesAsync(c, "1h", 12, ct)).Where(b => b.OpenMs < hourStart).ToList())
                    : (await market.KlinesAsync(c, "1d", 120, ct)).Where(b => b.OpenMs < dayStart).ToList() is var daily && strategy == CryptoRules.Smc
                        ? CryptoRules.SmcSetups(c, daily)
                        : CryptoRules.CrossSetups(c, daily).Where(s => s.Strategy == parent).ToList();
                if (setups.Count == 0 || !book.TryGetValue(c, out var q) || q.Bid <= 0) return;
                var px = (q.Bid + q.Ask) / 2;
                List<Candle>? quarters = null;
                if (parent == CryptoRules.Cross15m)
                    quarters = (await market.KlinesAsync(c, "15m", 8, ct, hourStart)).Where(b => b.CloseMs < now.ToUnixTimeMilliseconds()).ToList();
                foreach (var s in setups)
                {
                    var d = s.Side == SignalSides.Buy ? 1 : -1;
                    var beyond = (px - s.Level) * d > 0;
                    var dist = (s.Level / px - 1) * 100m * d; // positive = still to go
                    var status = s.Entry switch
                    {
                        CryptoEntry.Open => "Sweep: enters at the day's open if order flow passes",
                        CryptoEntry.Retest => (px - s.Stop) * d <= 0 ? "Invalid: price beyond the stop" : beyond ? "Waiting for price to touch the zone" : "In the zone: enters on reclaim",
                        _ when strategy != parent && (beyond || quarters?.Any(b => (b.Close - s.Level) * d > 0) == true) => "Broken out: waiting for the retest",
                        _ when strategy != parent => "Waiting for breakout, then retest",
                        _ when quarters is not null && quarters.Any(b => (b.Close - s.Level) * d > 0) => "Already closed beyond this hour",
                        _ => beyond ? (strategy == CryptoRules.FreshCross ? "Crossed today" : "Beyond: waits for a 15-min close") : "Waiting",
                    };
                    // SMC retests enter at the zone; crosses at the level.
                    var plan = CryptoRules.Plan(s, s.Level, out var why, showAnyway: true);
                    var risk = plan is var (st, _) ? Math.Abs(s.Level - st) : 0;
                    lock (rows)
                        rows.Add(new(c, s.Side, s.Strategy == CryptoRules.Smc ? $"SMC {s.Entry.ToString().ToLowerInvariant()}" : s.Strategy.Replace("crypto_", "").Replace('_', ' '),
                            px, s.Level, Math.Round(dist, 2), status, plan?.Stop, plan?.Target,
                            plan is null ? null : Math.Round(risk / s.Level * 100m, 2),
                            plan is var (_, tg) && risk > 0 ? Math.Round(Math.Abs(tg - s.Level) / risk, 2) : null,
                            why is null ? null : why == "rr_below_1.5" ? "Reward to risk below 1.5 at the level: skipped if it triggers" : why));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* a coin that fails is left out */ }
            finally { gate.Release(); }
        });
        await Task.WhenAll(tasks);
        // Nearest to triggering first; ones already through, then ones done for today, go last.
        return new(now, today.AddDays(-1), coins.Count,
            rows.OrderBy(r => r.Status.StartsWith("Already") || r.Status.StartsWith("Invalid") || r.Status.StartsWith("Crossed") ? 2 : r.DistancePct < 0 ? 1 : 0).ThenBy(r => Math.Abs(r.DistancePct)).ToList());
    }
}
