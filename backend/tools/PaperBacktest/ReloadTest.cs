using System.Reflection;
using StockYouNeed.Application.OrderFlow;

/// <summary>
/// Replays a restart at a given IST time today: PrepareAsync reloads the record up to then, and the first sample after
/// it is stepped through the 15-minute candles. Shows whether a candle closing across the restart is caught.
/// </summary>
public static class ReloadTest
{
    public static async Task RunAsync(IServiceProvider sp, string restartIst, string[] symbols)
    {
        var day = DateTime.Today;
        var at = new DateTimeOffset(day.Add(TimeSpan.Parse(restartIst)), TimeSpan.FromHours(5.5));
        var rec = sp.GetRequiredService<OrderFlowRecorder>();
        rec.Clock = () => at;
        await rec.PrepareAsync(at);
        var t = typeof(OrderFlowRecorder);
        var hours = (System.Collections.IDictionary)t.GetField("_hours", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(rec)!;
        var samples = (System.Collections.IDictionary)t.GetField("_samples", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(rec)!;
        var hourly = (System.Collections.IDictionary)t.GetField("_hourly", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(rec)!;
        var step = t.GetMethod("StepHour", BindingFlags.NonPublic | BindingFlags.Instance)!;
        using var scope = sp.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IOrderFlowRepository>();
        var all = await repo.TodaySamplesAsync(at.AddMinutes(10));
        foreach (var setups in hourly.Values.Cast<List<FlowSetup>>())
        {
            var s0 = setups[0];
            if (!symbols.Contains(s0.Symbol)) continue;
            var h = hours.Contains(s0.InstrumentId) ? hours[s0.InstrumentId] : null;
            var done = h?.GetType().GetField("Done")!.GetValue(h) as HashSet<string>;
            var window = samples.Contains(s0.InstrumentId) && FlowRules.Window((List<FlowSample>)samples[s0.InstrumentId]!) is not null;
            Console.WriteLine($"{s0.Symbol}: levels {string.Join(", ", setups.Select(s => $"{s.Side} {s.Level}"))}; done [{string.Join(",", done ?? [])}]; window ready {window}");
            var next = all[s0.InstrumentId].FirstOrDefault(x => x.Time > at);
            if (next is null) continue;
            var r = step.Invoke(rec, [s0.InstrumentId, next]);
            Console.WriteLine($"   first live sample {next.Time.ToOffset(TimeSpan.FromHours(5.5)):HH:mm:ss} spot {next.Spot}: candle closed = {r?.ToString() ?? "none"}"
                + (r is null ? "" : $" -> would judge: {string.Join(",", setups.Where(s => !done!.Contains(s.Side)).Select(s => s.Side))}"));
        }
    }
}
