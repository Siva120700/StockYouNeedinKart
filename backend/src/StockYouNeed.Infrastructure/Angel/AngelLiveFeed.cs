using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StockYouNeed.Application.Abstractions;
using StockYouNeed.Application.Options;

namespace StockYouNeed.Infrastructure.Angel;

/// <summary>
/// SmartAPI WebSocket 2.0 in SnapQuote mode: keeps the latest quote of every subscribed token in memory, shaped like a
/// REST quote (RawJson carries exchFeedTime, totBuyQuan, totSellQuan and depth), so readers cannot tell the two apart.
/// Connects on first use, reconnects on drops, and closes after ten minutes without readers.
/// </summary>
public sealed class AngelLiveFeed(AngelMarketDataClient angel, IOptions<AngelOptions> options, ILogger<AngelLiveFeed> log)
    : IAngelLiveFeed, IAsyncDisposable
{
    private const string Url = "wss://smartapisocket.angelone.in/smart-stream";
    private const int SnapQuote = 3;
    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    private static readonly Dictionary<string, int> ExchangeType = new(StringComparer.OrdinalIgnoreCase) { ["NSE"] = 1, ["NFO"] = 2 };

    private readonly ConcurrentDictionary<string, (AngelQuote Q, DateTimeOffset At)> _quotes = new();
    private readonly ConcurrentDictionary<string, byte> _wanted = new();
    private readonly ConcurrentQueue<string> _pending = new();
    private readonly object _gate = new();
    private Task? _loop;
    private CancellationTokenSource? _cts;
    private DateTimeOffset _lastUse;

    public bool Connected { get; private set; }
    public long Messages { get; private set; }

    private static string Key(string exchange, string token) => exchange.ToUpperInvariant() + "|" + token;

    public void Want(IReadOnlyDictionary<string, IReadOnlyList<string>> exchangeTokens)
    {
        _lastUse = DateTimeOffset.UtcNow;
        foreach (var (ex, tokens) in exchangeTokens)
        {
            if (!ExchangeType.ContainsKey(ex)) continue;
            foreach (var t in tokens)
                if (_wanted.TryAdd(Key(ex, t), 0)) _pending.Enqueue(Key(ex, t));
        }
        lock (_gate)
        {
            if (_loop is { IsCompleted: false }) return;
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => RunAsync(_cts.Token));
        }
    }

    public AngelQuote? Get(string exchange, string token, TimeSpan maxAge) =>
        _quotes.TryGetValue(Key(exchange, token), out var x) && DateTimeOffset.UtcNow - x.At <= maxAge ? x.Q : null;

    private async Task RunAsync(CancellationToken ct)
    {
        var o = options.Value;
        while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow - _lastUse < TimeSpan.FromMinutes(10))
        {
            try
            {
                var (jwt, feed) = await angel.FeedCredentialsAsync(ct);
                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("Authorization", jwt);
                ws.Options.SetRequestHeader("x-api-key", o.ApiKey);
                ws.Options.SetRequestHeader("x-client-code", o.ClientCode);
                ws.Options.SetRequestHeader("x-feed-token", feed);
                await ws.ConnectAsync(new Uri(Url), ct);
                Connected = true;
                log.LogInformation("Angel live feed connected; subscribing {Count} tokens", _wanted.Count);
                // Everything wanted so far is (re)subscribed on each new connection.
                while (_pending.TryDequeue(out _)) { }
                await SubscribeAsync(ws, _wanted.Keys.ToList(), ct);
                using var beat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pinger = PingAsync(ws, beat.Token);
                var buf = new byte[64 * 1024];
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    if (DateTimeOffset.UtcNow - _lastUse > TimeSpan.FromMinutes(10)) break;
                    var fresh = new List<string>();
                    while (_pending.TryDequeue(out var k)) fresh.Add(k);
                    if (fresh.Count > 0) await SubscribeAsync(ws, fresh, ct);
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(buf, ct);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                        ms.Write(buf, 0, r.Count);
                    } while (!r.EndOfMessage);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        log.LogWarning("Angel live feed closed by server: {Status} {Reason}", r.CloseStatus, r.CloseStatusDescription);
                        break;
                    }
                    if (r.MessageType == WebSocketMessageType.Binary && Parse(ms.ToArray()) is var (key, q))
                    {
                        _quotes[key] = (q, DateTimeOffset.UtcNow);
                        Messages++;
                    }
                }
                beat.Cancel();
                try { await pinger; } catch (OperationCanceledException) { }
                if (ws.State == WebSocketState.Open)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "idle", CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogWarning("Angel live feed: {Message}; reconnecting in 10s", ex.Message);
            }
            Connected = false;
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch (OperationCanceledException) { break; }
        }
        Connected = false;
        log.LogInformation("Angel live feed stopped (no readers)");
    }

    private static async Task PingAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var ping = Encoding.UTF8.GetBytes("ping");
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            await ws.SendAsync(ping, WebSocketMessageType.Text, true, ct);
        }
    }

    private static async Task SubscribeAsync(ClientWebSocket ws, List<string> keys, CancellationToken ct)
    {
        // Angel accepts up to 1000 tokens a connection; send in modest batches.
        foreach (var part in keys.Chunk(200))
        {
            var list = part.Select(k => k.Split('|')).GroupBy(k => ExchangeType[k[0]])
                .Select(g => new { exchangeType = g.Key, tokens = g.Select(k => k[1]).ToArray() }).ToArray();
            var msg = JsonSerializer.Serialize(new
            {
                correlationID = "syn" + Environment.TickCount64 % 100000,
                action = 1,
                @params = new { mode = SnapQuote, tokenList = list },
            });
            await ws.SendAsync(Encoding.UTF8.GetBytes(msg), WebSocketMessageType.Text, true, ct);
        }
    }

    /// <summary>One SnapQuote packet (little-endian, prices in paise). Null for anything shorter or unknown.</summary>
    public static (string Key, AngelQuote Q)? Parse(byte[] b)
    {
        if (b.Length < 123) return null;
        long L(int at) => BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(at, 8));
        double Dbl(int at) => BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan(at, 8));
        decimal P(int at) => L(at) / 100m;
        var exType = b[1];
        var ex = exType switch { 1 => "NSE", 2 => "NFO", _ => null };
        if (ex is null) return null;
        var token = Encoding.ASCII.GetString(b, 2, 25).TrimEnd('\0');
        var feedTime = DateTimeOffset.FromUnixTimeMilliseconds(L(35)).ToOffset(Ist);
        var q = new AngelQuote
        {
            Exchange = ex, SymbolToken = token, Ltp = P(43), TradeVolume = L(67),
            Open = P(91), High = P(99), Low = P(107), Close = P(115),
        };
        var raw = new Dictionary<string, object?>
        {
            ["exchFeedTime"] = feedTime.ToString("dd-MMM-yyyy HH:mm:ss", CultureInfo.InvariantCulture),
            ["totBuyQuan"] = (long)Dbl(75),
            ["totSellQuan"] = (long)Dbl(83),
            ["source"] = "ws",
        };
        if (b[0] == SnapQuote && b.Length >= 347)
        {
            q.OpenInterest = L(131);
            var levels = Enumerable.Range(0, 10).Select(i => 147 + i * 20).Select(at => (
                Flag: BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at, 2)),
                Qty: BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(at + 2, 8)),
                Price: BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(at + 10, 8)) / 100m,
                Orders: BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at + 18, 2)))).ToList();
            // The flag marks the side; whichever side quotes lower prices is the bid, so the flag's meaning need not be assumed.
            var sides = levels.GroupBy(x => x.Flag).ToList();
            if (sides.Count == 2)
            {
                var bidFlag = sides.OrderBy(g => g.Where(x => x.Price > 0).Select(x => x.Price).DefaultIfEmpty(decimal.MaxValue).Max()).First().Key;
                var buy = levels.Where(x => x.Flag == bidFlag && x.Price > 0).OrderByDescending(x => x.Price).ToList();
                var sell = levels.Where(x => x.Flag != bidFlag && x.Price > 0).OrderBy(x => x.Price).ToList();
                q.BestBid = buy.Count > 0 ? buy[0].Price : null;
                q.BestAsk = sell.Count > 0 ? sell[0].Price : null;
                raw["depth"] = new
                {
                    buy = buy.Select(x => new { price = x.Price, quantity = x.Qty, orders = x.Orders }),
                    sell = sell.Select(x => new { price = x.Price, quantity = x.Qty, orders = x.Orders }),
                };
            }
        }
        q.RawJson = JsonSerializer.Serialize(raw);
        return (Key(ex, token), q);
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_loop is not null) try { await _loop; } catch { /* shutting down */ }
    }
}
