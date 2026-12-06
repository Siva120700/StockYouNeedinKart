using Microsoft.Extensions.DependencyInjection;
using StockYouNeed.Application.Analyze;
using StockYouNeed.Application.News;
using StockYouNeed.Application.OptionsIntraday;
using StockYouNeed.Application.Outcomes;
using StockYouNeed.Application.Services;

namespace StockYouNeed.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddScoped<TokenSyncService>();
        services.AddScoped<MarketBarsSyncService>();
        services.AddScoped<IntradayBarsSyncService>();
        services.AddScoped<LtpPollService>();
        services.AddScoped<SignalOutcomeService>();
        services.AddScoped<NfoSyncService>();
        services.AddScoped<OptionsIntradayService>();
        services.AddScoped<Application.IndexOptions.NiftyOrbService>();
        services.AddScoped<Application.IndexOptions.NiftyOptionChainService>();
        services.AddScoped<Application.IndexOptions.IndexOptionNotificationService>();
        services.AddScoped<AnalysisRunService>();
        services.AddScoped<MomentumAnalysisService>();
        services.AddScoped<MomentumFuturesService>();
        services.AddScoped<LiquidityAnalysisService>();
        services.AddScoped<Application.Confluence.ConfluenceService>();
        services.AddScoped<Application.Breakout.BreakoutAnalysisService>();
        services.AddScoped<TradeConfidenceService>();
        services.AddScoped<AnalyzeStockService>();
        services.AddScoped<Application.SectorScope.SectorScopeService>();
        services.AddScoped<Application.SectorRotation.SectorRotationService>();
        services.AddScoped<SpikeScanService>();
        services.AddScoped<BacktestService>();
        services.AddScoped<Application.Paper.PaperTradingService>();
        services.AddSingleton<Application.OrderFlow.OrderFlowRecorder>();
        services.AddScoped<Application.OrderFlow.ClaudeTestScanner>();
        services.AddSingleton<Crypto.CryptoEngine>();
        services.AddSingleton<Application.IndexOptions.GammaWatch>();
        services.AddScoped<Application.IndexOptions.GammaQueryService>();
        services.AddScoped<Crypto.CryptoQueryService>();
        services.AddScoped<Crypto.CryptoScanner>();
        services.AddScoped<UniverseSeedService>();
        services.AddScoped<FnoUniverseSeedService>();
        services.AddScoped<MarketNewsService>();
        return services;
    }
}
