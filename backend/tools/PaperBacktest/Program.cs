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
    case "validate":
        await Validation.RunAsync(sp.GetRequiredService<IPaperRepository>(), args.ElementAtOrDefault(1) ?? "train");
        break;
    default:
        Console.WriteLine("usage: sync <database-dir> <angel-settings.json> | validate train|test");
        break;
}
