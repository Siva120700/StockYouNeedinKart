using StockYouNeed.Application.Abstractions;
using StockYouNeed.Infrastructure.Angel;

/// <summary>Subscribes a few futures over the WebSocket and compares the decoded quote with a REST quote.</summary>
public static class FeedTest
{
    public static async Task RunAsync(IServiceProvider sp, string[] tokens)
    {
        var feed = sp.GetRequiredService<AngelLiveFeed>();
        var angel = sp.GetRequiredService<IAngelMarketDataClient>();
        var ask = new Dictionary<string, IReadOnlyList<string>> { ["NFO"] = tokens };
        feed.Want(ask);
        for (var i = 0; i < 30 && tokens.Any(t => feed.Get("NFO", t, TimeSpan.FromMinutes(1)) is null); i++) await Task.Delay(1000);
        Console.WriteLine($"connected={feed.Connected} messages={feed.Messages}");
        var rest = (await angel.GetQuotesAsync("FULL", ask)).ToDictionary(q => q.SymbolToken);
        foreach (var t in tokens)
        {
            var w = feed.Get("NFO", t, TimeSpan.FromMinutes(1));
            rest.TryGetValue(t, out var r);
            Console.WriteLine($"{t}: WS ltp {w?.Ltp} vol {w?.TradeVolume} oi {w?.OpenInterest} bid {w?.BestBid} ask {w?.BestAsk}");
            Console.WriteLine($"{t}: API ltp {r?.Ltp} vol {r?.TradeVolume} oi {r?.OpenInterest} bid {r?.BestBid} ask {r?.BestAsk}");
            Console.WriteLine($"   ws raw {w?.RawJson[..Math.Min(260, w.RawJson.Length)]}");
        }
        Console.WriteLine($"API raw keys sample: {rest.Values.FirstOrDefault()?.RawJson[..Math.Min(300, rest.Values.First().RawJson.Length)]}");
    }
}
