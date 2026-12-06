using StockYouNeed.Application;
using StockYouNeed.Application.Paper;
using StockYouNeed.Infrastructure;
using StockYouNeed.Infrastructure.Persistence;

// sync <database-dir> <angel-settings.json>  |  validate train|test
// Database connection comes from Database__ConnectionString.
var b = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [] });
if (args.Length > 2 && args[2].EndsWith(".json")) b.Configuration.AddJsonFile(Path.GetFullPath(args[2]));
b.Configuration.AddEnvironmentVariables();
b.Services.AddApplication();
b.Services.AddInfrastructure(b.Configuration);
b.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
using var host = b.Build();
using var scope = host.Services.CreateScope();
var sp = scope.ServiceProvider;
switch (args.FirstOrDefault())
{
    case "sync":
        await sp.GetRequiredService<DatabaseMigrator>().MigrateAsync(Path.GetFullPath(args[1]));
        var r = await sp.GetRequiredService<PaperTradingService>().SyncAsync();
        Console.WriteLine($"ok {r.Ok} failed {string.Join(",", r.Failed)}");
        break;
    case "sync15m":
        await FifteenMinuteSync.RunAsync(sp, Path.GetFullPath(args[1]));
        break;
    case "sync1h":
        await LiquidityTest.SyncAsync(sp);
        break;
    case "repair1h":
        await LiquidityTest.RepairAsync(sp);
        break;
    case "liquidity":
        await LiquidityTest.RunAsync(sp, args.Length > 1 ? args[1..] : ["classic", "fresh", "v2"]);
        break;
    case "stoprule":
        await Validation.RunAsync(sp.GetRequiredService<IPaperRepository>(), args.ElementAtOrDefault(1) ?? "train", stopRuleOnly: true);
        break;
    case "feedtest":
        await FeedTest.RunAsync(sp, args[1..]);
        break;
    case "candles":
    {
        // candles <exchange> <token> <interval> "<from yyyy-MM-dd HH:mm>" "<to>"
        var angel = sp.GetRequiredService<StockYouNeed.Infrastructure.Angel.AngelMarketDataClient>();
        var m = typeof(StockYouNeed.Infrastructure.Angel.AngelMarketDataClient).GetMethod("FetchCandlesAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var task = (Task<IReadOnlyList<StockYouNeed.Application.Abstractions.AngelCandle>>)m.Invoke(angel,
            [args[1], args[2], args[3], DateTime.Parse(args[4]), DateTime.Parse(args[5]), CancellationToken.None])!;
        foreach (var c in await task) Console.WriteLine($"{c.BarTime:HH:mm} O {c.Open} H {c.High} L {c.Low} C {c.Close} V {c.Volume}");
        break;
    }
    case "reloadtest":
        await ReloadTest.RunAsync(sp, args[1], args[2..]);
        break;
    case "gammatest":
    {
        // gammatest "2026-12-08 14:00": one gamma-watch tick as if it were that IST time (quotes are live/last).
        var w = sp.GetRequiredService<StockYouNeed.Application.IndexOptions.GammaWatch>();
        var t = new DateTimeOffset(DateTime.Parse(args[1]), TimeSpan.FromHours(5.5));
        w.Clock = () => t;
        await w.TickAsync();
        foreach (var ix in StockYouNeed.Application.IndexOptions.GammaWatch.Indices)
        {
            var v = await sp.GetRequiredService<StockYouNeed.Application.IndexOptions.GammaQueryService>().ViewAsync(ix.Name);
            Console.WriteLine($"{ix.Name}: next expiry {v.NextExpiry}; latest {v.Latest}");
        }
        break;
    }
    case "cryptoreplay":
        await CryptoReplay.RunAsync(sp, int.Parse(args.ElementAtOrDefault(1) ?? "3"), Path.GetFullPath("results"));
        break;
    case "validate":
        await Validation.RunAsync(sp.GetRequiredService<IPaperRepository>(), args.ElementAtOrDefault(1) ?? "train");
        break;
    default:
        Console.WriteLine("usage: sync <database-dir> <angel-settings.json> | validate train|test");
        break;
}
