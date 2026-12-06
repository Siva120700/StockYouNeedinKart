using StockYouNeed.Application.Crypto;

namespace StockYouNeed.Worker;

/// <summary>Crypto paper wallets, every minute, 24/7. A database lock keeps a second Worker idle.</summary>
public sealed class CryptoHostedService(IServiceProvider sp, CryptoEngine engine, ILogger<CryptoHostedService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = sp.CreateAsyncScope();
                await using var held = await scope.ServiceProvider.GetRequiredService<ICryptoRepository>().TryLockAsync(stoppingToken);
                if (held is not null)
                    while (!stoppingToken.IsCancellationRequested)
                    {
                        var start = DateTimeOffset.UtcNow;
                        try { await engine.TickAsync(stoppingToken); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning("Crypto: {Message}", ex.Message); }
                        // Just after each minute turns, so the last minute's candle is closed.
                        var next = new DateTimeOffset(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0, TimeSpan.Zero).AddMinutes(1).AddSeconds(3);
                        var left = next - DateTimeOffset.UtcNow;
                        if (left > TimeSpan.Zero) await Task.Delay(left, stoppingToken);
                    }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Crypto: {Message}", ex.Message);
            }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}
