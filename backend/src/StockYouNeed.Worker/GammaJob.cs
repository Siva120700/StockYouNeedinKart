using StockYouNeed.Application.IndexOptions;

namespace StockYouNeed.Worker;

/// <summary>
/// Expiry-day gamma-watch for NIFTY, BANKNIFTY and SENSEX, once a minute in market hours; each index is only read on
/// its own expiry days. Contracts and expiry calendars are loaded at start-up and each morning.
/// </summary>
public sealed class GammaHostedService(GammaWatch watch, ILogger<GammaHostedService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        try { await watch.PrepareAsync(stoppingToken); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning("Gamma watch prepare: {Message}", ex.Message); }
        while (!stoppingToken.IsCancellationRequested)
        {
            var start = DateTimeOffset.UtcNow;
            if (GammaWatch.InSession(start))
            {
                try { await watch.TickAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning("Gamma watch: {Message}", ex.Message); }
            }
            // Half a minute past each minute, clear of the order-flow sweep at :56.
            var next = new DateTimeOffset(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0, TimeSpan.Zero).AddMinutes(1).AddSeconds(30);
            var left = next - DateTimeOffset.UtcNow;
            if (left > TimeSpan.Zero) await Task.Delay(left, stoppingToken);
        }
    }
}
