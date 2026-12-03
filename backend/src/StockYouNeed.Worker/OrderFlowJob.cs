using StockYouNeed.Application.OrderFlow;

namespace StockYouNeed.Worker;

/// <summary>Minute-by-minute order-flow recording in market hours. A database lock keeps a second Worker idle.</summary>
public sealed class OrderFlowHostedService : BackgroundService
{
    // After the 08:00 daily sync, early enough to finish history and contracts before the bell.
    private static readonly TimeOnly Prepare = new(8, 30);
    private static readonly TimeOnly Open = new(9, 15);
    private static readonly TimeOnly Close = new(15, 30);

    private readonly IServiceProvider _sp;
    private readonly OrderFlowRecorder _recorder;
    private readonly ILogger<OrderFlowHostedService> _log;

    public OrderFlowHostedService(IServiceProvider sp, OrderFlowRecorder recorder, ILogger<OrderFlowHostedService> log)
    {
        _sp = sp;
        _recorder = recorder;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            if (!OrderFlowRecorder.IsBetween(DateTimeOffset.UtcNow, Prepare, Close)) continue;
            try
            {
                await using var scope = _sp.CreateAsyncScope();
                await using var held = await scope.ServiceProvider.GetRequiredService<IOrderFlowRepository>()
                    .TryLockAsync(stoppingToken);
                if (held is not null) await RecordAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning("Order flow: {Message}", ex.Message);
            }
        }
    }

    private async Task RecordAsync(CancellationToken ct)
    {
        while (OrderFlowRecorder.IsBetween(DateTimeOffset.UtcNow, Prepare, Close))
        {
            var start = DateTimeOffset.UtcNow;
            try
            {
                await _recorder.PrepareAsync(start, ct);
                start = DateTimeOffset.UtcNow;
                if (OrderFlowRecorder.IsBetween(start, Open, Close))
                {
                    var n = await _recorder.SweepAsync(ct);
                    var o = n > 0 ? await _recorder.SweepOptionsAsync(start.AddSeconds(50), ct) : 0;
                    _log.LogInformation("Order flow: {Futures} futures, {Options} options recorded", n, o);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning("Order flow: {Message}", ex.Message);
            }
            var left = start.AddMinutes(1) - DateTimeOffset.UtcNow;
            if (left > TimeSpan.Zero) await Task.Delay(left, ct);
        }
    }
}
