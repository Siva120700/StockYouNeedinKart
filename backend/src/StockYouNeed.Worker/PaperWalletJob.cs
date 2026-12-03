using StockYouNeed.Application.Paper;

namespace StockYouNeed.Worker;

/// <summary>Advances paper wallets once per completed NSE session (after 16:00 IST); retries every 30 minutes on failure.</summary>
public sealed class PaperWalletHostedService : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<PaperWalletHostedService> _logger;

    public PaperWalletHostedService(IServiceProvider sp, ILogger<PaperWalletHostedService> logger)
    {
        _sp = sp;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateOnly? done = null;
        // Let the startup daily sync go first; both are rate-limited by Angel.
        await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            var due = PaperTradingService.LastCompleteDate(DateTimeOffset.UtcNow);
            if (done != due)
            {
                try
                {
                    await using var scope = _sp.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<PaperTradingService>().AdvanceAllAsync(stoppingToken);
                    done = due;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Paper wallets: {Message}", ex.Message);
                }
            }
            await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken);
        }
    }
}
