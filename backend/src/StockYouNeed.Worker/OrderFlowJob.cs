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
                    var (live, rest, up) = _recorder.TakeFeedStats();
                    _log.LogInformation("Order flow: {Futures} futures, {Options} options recorded ({Live} quotes from live feed{Up}, {Rest} via API)",
                        n, o, live, up ? "" : " [feed down]", rest);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning("Order flow: {Message}", ex.Message);
            }
            // Until the next minute's sweep, re-price open trades from the live feed every 10 seconds.
            var next = start.AddMinutes(1);
            while (DateTimeOffset.UtcNow < next)
            {
                var wait = next - DateTimeOffset.UtcNow;
                await Task.Delay(wait < TimeSpan.FromSeconds(10) ? wait : TimeSpan.FromSeconds(10), ct);
                if (next - DateTimeOffset.UtcNow < TimeSpan.FromSeconds(3) || !OrderFlowRecorder.IsBetween(DateTimeOffset.UtcNow, Open, Close)) continue;
                try { await _recorder.QuickCheckAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning("Order flow quick check: {Message}", ex.Message); }
            }
        }
    }
}
