using System.Globalization;
using System.Text.Json;
using StockYouNeed.Application.Crypto;

namespace StockYouNeed.Infrastructure.Crypto;

/// <summary>Binance USD-M futures public endpoints. No key needed; nothing is ever ordered.</summary>
public sealed class BinanceFuturesClient(HttpClient http) : ICryptoMarket
{
    private const string Base = "https://fapi.binance.com";
    private static readonly HashSet<string> Stable = ["USDCUSDT", "FDUSDUSDT", "TUSDUSDT", "BUSDUSDT", "USDPUSDT", "DAIUSDT"];

    private async Task<JsonElement> GetAsync(string path, CancellationToken ct)
    {
        using var res = await http.GetAsync(Base + path, ct);
        res.EnsureSuccessStatusCode();
        await using var s = await res.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct);
        return doc.RootElement.Clone();
    }

    private static decimal D(JsonElement e) =>
        e.ValueKind == JsonValueKind.String ? decimal.Parse(e.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture) : e.GetDecimal();

    public async Task<List<string>> TopSymbolsAsync(int n, CancellationToken ct)
    {
        var info = await GetAsync("/fapi/v1/exchangeInfo", ct);
        var perps = info.GetProperty("symbols").EnumerateArray()
            .Where(s => s.GetProperty("contractType").GetString() == "PERPETUAL" && s.GetProperty("quoteAsset").GetString() == "USDT"
                        && s.GetProperty("status").GetString() == "TRADING")
            .Select(s => s.GetProperty("symbol").GetString()!).Where(s => !Stable.Contains(s)).ToHashSet();
        var t = await GetAsync("/fapi/v1/ticker/24hr", ct);
        return t.EnumerateArray().Select(x => (S: x.GetProperty("symbol").GetString()!, V: D(x.GetProperty("quoteVolume"))))
            .Where(x => perps.Contains(x.S)).OrderByDescending(x => x.V).Take(n).Select(x => x.S).ToList();
    }

    public async Task<List<Candle>> KlinesAsync(string symbol, string interval, int limit, CancellationToken ct, long? startMs = null)
    {
        var a = await GetAsync($"/fapi/v1/klines?symbol={symbol}&interval={interval}&limit={limit}" + (startMs is long s ? $"&startTime={s}" : ""), ct);
        return a.EnumerateArray().Select(k => new Candle(k[0].GetInt64(), k[6].GetInt64(), D(k[1]), D(k[2]), D(k[3]), D(k[4]), D(k[5]), D(k[9]))).ToList();
    }

    public async Task<Dictionary<string, (decimal Bid, decimal Ask)>> BookAsync(CancellationToken ct)
    {
        var a = await GetAsync("/fapi/v1/ticker/bookTicker", ct);
        return a.EnumerateArray().ToDictionary(x => x.GetProperty("symbol").GetString()!, x => (D(x.GetProperty("bidPrice")), D(x.GetProperty("askPrice"))));
    }

    public async Task<List<decimal>> OpenInterestAsync(string symbol, int limit, CancellationToken ct)
    {
        var a = await GetAsync($"/futures/data/openInterestHist?symbol={symbol}&period=5m&limit={limit}", ct);
        return a.EnumerateArray().Select(x => D(x.GetProperty("sumOpenInterest"))).ToList();
    }
}
