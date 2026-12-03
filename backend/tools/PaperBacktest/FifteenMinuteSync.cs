using System.Globalization;
using StockYouNeed.Application.Abstractions;
using StockYouNeed.Application.Paper;

/// <summary>Downloads a year of 15-minute candles for every stock with daily history into a CSV file (no database writes).</summary>
static class FifteenMinuteSync
{
    public static async Task RunAsync(IServiceProvider sp, string outPath, int days = 365)
    {
        var angel = sp.GetRequiredService<IAngelMarketDataClient>();
        var tokens = (await sp.GetRequiredService<IInstrumentRepository>().GetActiveTokensForUniversesAsync())
            .GroupBy(t => t.InstrumentId).Select(g => g.First()).OrderBy(t => t.AppSymbol).ToList();
        var end = PaperTradingService.LastCompleteDate(DateTimeOffset.UtcNow).ToDateTime(new TimeOnly(15, 30));
        var done = File.Exists(outPath)
            ? File.ReadLines(outPath).Skip(1).Select(l => l[..l.IndexOf(',')]).ToHashSet() : [];
        if (!File.Exists(outPath)) await File.WriteAllTextAsync(outPath, "symbol,t,open,high,low,close,volume\n");
        var failed = new List<string>();
        foreach (var t in tokens.Where(t => !done.Contains(t.AppSymbol)))
        {
            var rows = new List<AngelCandle>();
            // Angel allows 200 days of 15-minute data per request.
            for (var from = end.Date.AddDays(-days); from < end; from = from.AddDays(AngelHistoricalLimits.FifteenMinute - 1))
            {
                var to = from.AddDays(AngelHistoricalLimits.FifteenMinute - 1) is var x && x < end ? x : end;
                IReadOnlyList<AngelCandle> c = [];
                for (var a = 0; a < 4 && c.Count == 0; a++)
                {
                    if (a > 0) await Task.Delay(TimeSpan.FromSeconds(3 << a));
                    try { c = await angel.GetFifteenMinuteCandlesAsync(t.Exchange, t.SymbolToken, from, to); }
                    catch (Exception ex) { Console.WriteLine($"{t.AppSymbol}: {ex.Message}"); }
                }
                rows.AddRange(c);
            }
            if (rows.Count == 0) { failed.Add(t.AppSymbol); continue; }
            await File.AppendAllLinesAsync(outPath, rows.Where(c => c.BarTime is not null && c.Open > 0)
                .GroupBy(c => c.BarTime!.Value).Select(g => g.Last()).OrderBy(c => c.BarTime)
                .Select(c => string.Join(',', t.AppSymbol, c.BarTime!.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    c.Open.ToString(CultureInfo.InvariantCulture), c.High.ToString(CultureInfo.InvariantCulture),
                    c.Low.ToString(CultureInfo.InvariantCulture), c.Close.ToString(CultureInfo.InvariantCulture), c.Volume)));
            Console.WriteLine($"{t.AppSymbol}: {rows.Count} bars");
        }
        Console.WriteLine($"15m sync done; failed {string.Join(",", failed)}");
    }
}
