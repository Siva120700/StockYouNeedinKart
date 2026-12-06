using StockYouNeed.Application.Abstractions;
using StockYouNeed.Application.Services;
using StockYouNeed.Domain;
using HotChocolate;

namespace StockYouNeed.Api.GraphQL;

public sealed class Query
{
    /// <summary>Live paper wallets (Rs 3,00,000 each) for the order-flow strategies. Shared, not per user.</summary>
    public async Task<IReadOnlyList<Application.OrderFlow.StrategyWalletView>> StrategyWallets(
        [Service] Application.OrderFlow.IOrderFlowRepository flow,
        CancellationToken ct)
        => await flow.WalletViewsAsync(ct);

    /// <summary>Expiry-day gamma-watch for one index (NIFTY, BANKNIFTY, SENSEX): latest score and alerts with outcomes.</summary>
    public async Task<Application.IndexOptions.GammaView> GammaWatch(
        string index,
        [Service] Application.IndexOptions.GammaQueryService gamma,
        CancellationToken ct)
    {
        try { return await gamma.ViewAsync(index, ct); }
        catch (ArgumentException ex) { throw new GraphQLException(ex.Message); }
    }

    /// <summary>Crypto paper wallets (Rs 1,00,000 at 2x and at 5x) for one strategy, with its signal log.</summary>
    public async Task<Application.Crypto.CryptoStrategyView> CryptoWallets(
        string strategy,
        [Service] Application.Crypto.CryptoQueryService crypto,
        CancellationToken ct)
        => await crypto.ViewAsync(strategy, ct);

    /// <summary>Read-only crypto scan: today's setups for one strategy against the live price.</summary>
    public async Task<Application.Crypto.CryptoScan> CryptoScan(
        string strategy,
        [Service] Application.Crypto.CryptoScanner scanner,
        CancellationToken ct)
    {
        try { return await scanner.ScanAsync(strategy, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new GraphQLException(ex.Message); }
    }

    /// <summary>Binance futures candles: "5m", "15m", "1h" or "1d".</summary>
    public async Task<IReadOnlyList<Application.OrderFlow.ChartBar>> CryptoChart(
        string symbol,
        string interval,
        [Service] Application.Crypto.ICryptoMarket market,
        CancellationToken ct)
    {
        try { return await Application.Crypto.CryptoQueryService.ChartAsync(market, symbol, interval, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new GraphQLException(ex.Message); }
    }

    /// <summary>Candles for the chart window: interval "5m" (recorded today), "1h" or "1d".</summary>
    public async Task<IReadOnlyList<Application.OrderFlow.ChartBar>> StockChart(
        string symbol,
        string interval,
        [Service] Application.OrderFlow.IOrderFlowRepository flow,
        CancellationToken ct)
    {
        try { return await flow.ChartBarsAsync(symbol, interval, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new GraphQLException(ex.Message); }
    }

    /// <summary>Manual scan: today's setups for one Claude Test strategy, from the last completed session. Read only.</summary>
    public async Task<Application.OrderFlow.ClaudeTestScan> ClaudeTestScan(
        string strategy,
        [Service] Application.OrderFlow.ClaudeTestScanner scanner,
        CancellationToken ct)
    {
        try { return await scanner.ScanAsync(strategy, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new GraphQLException(ex.Message); }
    }

    public async Task<IReadOnlyList<Application.Paper.PaperWalletView>> PaperWallets(
        [Service] ICurrentUserAccessor user,
        [Service] Application.Paper.PaperTradingService paper,
        CancellationToken ct)
        => await paper.GetAsync(user.UserId, ct);

    public async Task<UserRow?> Me(
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        CancellationToken ct)
        => await portfolio.GetUserAsync(user.UserId, ct);

    public async Task<IReadOnlyList<MarketLtpRow>> Ltp(
        [Service] IMarketDataRepository market,
        CancellationToken ct)
        => await market.GetUniverseLtpAsync(ct);

    public async Task<IReadOnlyList<MarketBarRow>> MarketBars(
        Guid? instrumentId,
        int limitDays,
        [Service] IMarketDataRepository market,
        CancellationToken ct)
        => await market.GetBarsAsync(instrumentId, limitDays <= 0 ? 10 : limitDays, ct);

    public async Task<IReadOnlyList<Instrument>> Universes(
        [Service] IInstrumentRepository instruments,
        CancellationToken ct)
        => await instruments.GetUniverseEquitiesAsync(ct);

    public async Task<IReadOnlyList<AnalysisSignalRow>> Signals(
        Guid? runId,
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        [Service] Application.SectorScope.SectorScopeService sectorScope,
        [Service] Application.SectorRotation.SectorRotationService sectorRotation,
        CancellationToken ct)
    {
        try
        {
            var rows = await portfolio.GetSignalsAsync(user.UserId, runId, ct);
            rows = await sectorScope.RankAsync(rows, ct);
            return await sectorRotation.ApplyToSignalsAsync(rows, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<IReadOnlyList<LiquiditySignalRow>> LiquiditySignals(
        Guid? runId,
        string? ruleset,
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        [Service] Application.SectorScope.SectorScopeService sectorScope,
        CancellationToken ct)
        => await sectorScope.RankAsync(
            await portfolio.GetLiquiditySignalsAsync(user.UserId, runId, ruleset ?? "classic", ct), ct);

    public async Task<IReadOnlyList<MomentumSignalRow>> MomentumSignals(
        Guid? runId,
        string? ruleset,
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        [Service] Application.SectorScope.SectorScopeService sectorScope,
        CancellationToken ct)
        => await sectorScope.RankAsync(
            await portfolio.GetMomentumSignalsAsync(user.UserId, runId, ruleset ?? "v2", ct), ct);

    public async Task<MomentumFuturesSuggestionRow> MomentumFuturesSuggestion(
        Guid instrumentId,
        string side,
        decimal entryPrice,
        decimal initialStopLoss,
        decimal? targetT1,
        decimal? targetT2,
        decimal? targetT3,
        [Service] MomentumFuturesService futures,
        CancellationToken ct)
        => await futures.GetSuggestionAsync(
            instrumentId, side, entryPrice, initialStopLoss, targetT1, targetT2, targetT3, ct);

    public async Task<IReadOnlyList<ConfluenceSignalRow>> ConfluenceSignals(
        [Service] ICurrentUserAccessor user,
        [Service] Application.Confluence.ConfluenceService confluence,
        [Service] Application.SectorScope.SectorScopeService sectorScope,
        CancellationToken ct)
        => await sectorScope.RankAsync(await confluence.GetSignalsAsync(user.UserId, ct), ct);

    public async Task<IReadOnlyList<BreakoutConfirmationRow>> BreakoutConfirmations(
        Guid? runId,
        [Service] ICurrentUserAccessor user,
        [Service] Application.Breakout.BreakoutAnalysisService breakout,
        [Service] Application.SectorScope.SectorScopeService sectorScope,
        CancellationToken ct)
        => await sectorScope.RankAsync(await breakout.GetConfirmationsAsync(user.UserId, runId, ct), ct);

    public async Task<IReadOnlyList<TradeConfidenceScoreRow>> TradeConfidenceScores(
        Guid? runId,
        [Service] ICurrentUserAccessor user,
        [Service] TradeConfidenceService tradeScore,
        [Service] Application.SectorScope.SectorScopeService sectorScope,
        [Service] Application.SectorRotation.SectorRotationService sectorRotation,
        CancellationToken ct)
    {
        var rows = await sectorScope.RankAsync(await tradeScore.GetScoresAsync(user.UserId, runId, ct), ct);
        return await sectorRotation.ApplyToTradeScoresAsync(rows, ct);
    }

    public async Task<SectorRotationSnapshot> SectorRotation(
        [Service] Application.SectorRotation.SectorRotationService sectorRotation,
        CancellationToken ct)
        => await sectorRotation.GetSnapshotAsync(ct);

    public async Task<AnalyzeStockResult> AnalyzeStock(
        Guid instrumentId,
        [Service] ICurrentUserAccessor user,
        [Service] Application.Analyze.AnalyzeStockService analyze,
        CancellationToken ct)
    {
        try
        {
            return await analyze.AnalyzeAsync(user.UserId, instrumentId, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<IReadOnlyList<OpenPositionRow>> OpenPositions(
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        CancellationToken ct)
    {
        await portfolio.RefreshPositionMarksFromLtpAsync(user.UserId, ct);
        return await portfolio.GetOpenPositionsAsync(user.UserId, ct);
    }

    public async Task<IReadOnlyList<WatchlistItemRow>> Watchlist(
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        CancellationToken ct)
        => await portfolio.GetWatchlistAsync(user.UserId, ct);

    public async Task<IReadOnlyList<OptionsIntradayRecommendationRow>> OptionsIntradayRecommendations(
        Guid? runId,
        [Service] ICurrentUserAccessor user,
        [Service] Application.OptionsIntraday.OptionsIntradayService options,
        [Service] Application.SectorScope.SectorScopeService sectorScope,
        CancellationToken ct)
    {
        try
        {
            var recs = await options.GetRecommendationsAsync(user.UserId, runId, ct);
            return await sectorScope.RankAsync(recs, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<SectorScopeSnapshot> SectorScope(
        [Service] Application.SectorScope.SectorScopeService sectorScope,
        CancellationToken ct)
        => await sectorScope.GetSnapshotAsync(ct);

    public async Task<IReadOnlyList<SpikeScanRow>> SpikeScan(
        [Service] SpikeScanService spikeScan,
        CancellationToken ct)
        => await spikeScan.GetLatestAsync(ct);

    public async Task<Application.IndexOptions.NiftyOptionChainSnapshot> NiftyOptionChain(
        [Service] IInstrumentRepository instruments,
        [Service] IMarketDataRepository market,
        [Service] Application.IndexOptions.NiftyOptionChainService chain,
        CancellationToken ct)
    {
        try
        {
            await instruments.SeedSectorIndexIfMissingAsync("NIFTY", "Nifty 50", ct);
            var nifty = await instruments.FindBySymbolAsync("NIFTY", ct)
                ?? throw new InvalidOperationException("NIFTY instrument not found.");
            var ltp = (await market.GetAllLtpAsync(ct))
                .FirstOrDefault(r => r.InstrumentId == nifty.Id);
            var spot = ltp?.Ltp ?? 0m;
            return await chain.GetSnapshotAsync(nifty.Id, spot, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<IReadOnlyList<NiftyOrbRecommendationRow>> NiftyOrbRecommendations(
        Guid? runId,
        [Service] ICurrentUserAccessor user,
        [Service] Application.IndexOptions.NiftyOrbService niftyOrb,
        CancellationToken ct)
    {
        try
        {
            return await niftyOrb.GetRecommendationsAsync(user.UserId, runId, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<IReadOnlyList<IndexOptionNotificationRow>> IndexOptionNotifications(
        bool unreadOnly,
        int limit,
        [Service] ICurrentUserAccessor user,
        [Service] Application.IndexOptions.IndexOptionNotificationService notifications,
        CancellationToken ct)
    {
        try
        {
            return await notifications.GetAsync(user.UserId, unreadOnly, limit <= 0 ? 30 : limit, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<IReadOnlyList<MarketNewsItem>> MarketNews(
        int? limit,
        [Service] Application.News.MarketNewsService news,
        CancellationToken ct)
    {
        try
        {
            return await news.GetNewsAsync(limit ?? 40, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<IReadOnlyList<BacktestNoteRow>> BacktestNotes(
        Guid? instrumentId,
        string? strategy,
        [Service] ICurrentUserAccessor user,
        [Service] IBacktestRepository backtest,
        CancellationToken ct)
    {
        try
        {
            return await backtest.GetNotesAsync(user.UserId, instrumentId, NormalizeStrategy(strategy), ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<BacktestSymbolSummary> BacktestSummary(
        Guid instrumentId,
        string? strategy,
        double? minRiskReward,
        bool? sectorConfirmedOnly,
        [Service] ICurrentUserAccessor user,
        [Service] IBacktestRepository backtest,
        CancellationToken ct)
    {
        try
        {
            decimal? minRr = minRiskReward is null ? null : (decimal)minRiskReward.Value;
            return await backtest.GetSymbolSummaryAsync(
                user.UserId, instrumentId, NormalizeStrategy(strategy), minRr,
                sectorConfirmedOnly == true, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<IReadOnlyList<BacktestSymbolSummary>> BacktestSummaries(
        string? strategy,
        double? minRiskReward,
        bool? sectorConfirmedOnly,
        [Service] ICurrentUserAccessor user,
        [Service] IBacktestRepository backtest,
        CancellationToken ct)
    {
        try
        {
            decimal? minRr = minRiskReward is null ? null : (decimal)minRiskReward.Value;
            return await backtest.GetSummariesAsync(
                user.UserId, NormalizeStrategy(strategy), minRr,
                sectorConfirmedOnly == true, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<IReadOnlyList<SignalOutcomeRow>> SignalOutcomes(
        string? strategy,
        string? result,
        bool? sectorConfirmedOnly,
        DateOnly? fromDate,
        DateOnly? toDate,
        [Service] ICurrentUserAccessor user,
        [Service] Application.Outcomes.SignalOutcomeService outcomes,
        CancellationToken ct)
    {
        try
        {
            var (from, to) = NormalizeDateRange(fromDate, toDate);
            return await outcomes.GetOutcomesAsync(
                user.UserId, NormalizeStrategy(strategy), NormalizeOutcomeResult(result),
                sectorConfirmedOnly == true, from, to, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<IReadOnlyList<SignalOutcomeSummary>> SignalOutcomeSummaries(
        string? strategy,
        bool? sectorConfirmedOnly,
        DateOnly? fromDate,
        DateOnly? toDate,
        [Service] ICurrentUserAccessor user,
        [Service] Application.Outcomes.SignalOutcomeService outcomes,
        CancellationToken ct)
    {
        try
        {
            var (from, to) = NormalizeDateRange(fromDate, toDate);
            return await outcomes.GetSummariesAsync(
                user.UserId, NormalizeStrategy(strategy), sectorConfirmedOnly == true, from, to, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    private static string? NormalizeStrategy(string? strategy)
    {
        if (string.IsNullOrWhiteSpace(strategy)) return null;
        var s = strategy.Trim().ToLowerInvariant();
        return s is "signals" or "liquidity" or "liquidity_fresh" or "liquidity_v2" or "confluence" or "trade_score" or "breakout" or "momentum_v2" or "momentum_v3" or "options_intraday" or "nifty_orb" or "nifty_orb_liq_v2" or "nifty_liq_breakout" or "nifty_breakout_volume" or "nifty_hero_zero" or "nifty_breakout_chain" or "nifty_momentum_v2" ? s : null;
    }

    private static string? NormalizeOutcomeResult(string? result)
    {
        if (string.IsNullOrWhiteSpace(result)) return null;
        var s = result.Trim().ToLowerInvariant();
        return s is "target" or "sl" or "open" or "time_stop" ? s : null;
    }

    /// <summary>Inclusive signal-date range; swaps if from &gt; to.</summary>
    private static (DateOnly? From, DateOnly? To) NormalizeDateRange(DateOnly? fromDate, DateOnly? toDate)
    {
        if (fromDate is null || toDate is null || fromDate <= toDate)
            return (fromDate, toDate);
        return (toDate, fromDate);
    }
}

public sealed class Mutation
{
    /// <summary>Shows trading-rule rejections to the user instead of a generic execution error.</summary>
    private static async Task<T> Rule<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (InvalidOperationException ex) { throw new GraphQLException(ex.Message); }
    }

    /// <summary>Starts a Rs 3,00,000 wallet for the strategy; an existing one loses its history.</summary>
    public async Task<Application.Paper.PaperWalletView> ResetPaperWallet(
        string strategy,
        [Service] ICurrentUserAccessor user,
        [Service] Application.Paper.PaperTradingService paper,
        CancellationToken ct)
    {
        try { return await paper.ResetAsync(user.UserId, strategy, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new GraphQLException(ex.Message); }
    }

    public async Task<IReadOnlyList<Application.Paper.PaperWalletView>> AdvancePaperWallets(
        [Service] ICurrentUserAccessor user,
        [Service] Application.Paper.PaperTradingService paper,
        CancellationToken ct)
    {
        try
        {
            await paper.AdvanceAllAsync(ct);
            return await paper.GetAsync(user.UserId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new GraphQLException(ex.Message); }
    }

    public async Task<Application.Paper.PaperBacktestResult> RunPaperBacktest(
        string strategy,
        DateOnly from,
        DateOnly to,
        [Service] ICurrentUserAccessor user,
        [Service] Application.Paper.PaperTradingService paper,
        CancellationToken ct)
    {
        try { return await paper.BacktestAsync(user.UserId, strategy, from, to, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new GraphQLException(ex.Message); }
    }

    public async Task<AnalysisRunRow> RunAnalysis(
        bool includeNifty50,
        bool includeNifty100,
        bool includeWatchlist,
        bool includeSectorCheck,
        [Service] ICurrentUserAccessor user,
        [Service] AnalysisRunService analysis,
        CancellationToken ct)
    {
        try
        {
            return await analysis.RunAsync(
                user.UserId,
                includeNifty50,
                includeNifty100,
                includeWatchlist,
                AnalysisTriggers.ManualRun,
                includeSectorCheck,
                ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<AnalysisRunRow> RunLiquidityAnalysis(
        bool includeNifty50,
        bool includeNifty100,
        bool includeWatchlist,
        string? ruleset,
        bool? requireRetest,
        bool? requireRelativeStrength,
        [Service] ICurrentUserAccessor user,
        [Service] LiquidityAnalysisService analysis,
        CancellationToken ct)
        => await analysis.RunAsync(
            user.UserId,
            includeNifty50,
            includeNifty100,
            includeWatchlist,
            "manual",
            ct,
            ruleset ?? "classic",
            requireRetest ?? false,
            requireRelativeStrength ?? false);

    public async Task<IReadOnlyList<SpikeScanRow>> RunSpikeScan(
        [Service] SpikeScanService spikeScan,
        CancellationToken ct)
    {
        try
        {
            return await spikeScan.RunAsync(ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<AnalysisRunRow> RunMomentumAnalysis(
        bool includeNifty50,
        bool includeNifty100,
        bool includeWatchlist,
        string? ruleset,
        [Service] ICurrentUserAccessor user,
        [Service] MomentumAnalysisService analysis,
        CancellationToken ct)
    {
        try
        {
            return await analysis.RunAsync(
                user.UserId,
                includeNifty50,
                includeNifty100,
                includeWatchlist,
                "manual",
                ruleset ?? "v2",
                ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<TradeConfidenceRunRow> RunTradeConfidenceAnalysis(
        bool refreshSignals,
        bool refreshLiquidity,
        [Service] ICurrentUserAccessor user,
        [Service] TradeConfidenceService tradeScore,
        CancellationToken ct)
    {
        try
        {
            return await tradeScore.RunAsync(user.UserId, refreshSignals, refreshLiquidity, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<BreakoutAnalysisRunRow> RunBreakoutAnalysis(
        [Service] ICurrentUserAccessor user,
        [Service] Application.Breakout.BreakoutAnalysisService breakout,
        CancellationToken ct)
    {
        try
        {
            return await breakout.RunAsync(user.UserId, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<bool> AddToWatchlist(
        Guid instrumentId,
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        CancellationToken ct)
    {
        await portfolio.AddWatchlistAsync(user.UserId, instrumentId, ct);
        return true;
    }

    public async Task<bool> RemoveFromWatchlist(
        Guid instrumentId,
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        CancellationToken ct)
    {
        await portfolio.RemoveWatchlistAsync(user.UserId, instrumentId, ct);
        return true;
    }

    public async Task<Guid> OpenPositionFromSignal(
        Guid signalId,
        int quantityLots,
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        CancellationToken ct)
        => await Rule(async () => await portfolio.OpenPositionFromSignalAsync(
            user.UserId, signalId, quantityLots <= 0 ? 1 : quantityLots, ct));

    public async Task<Guid> OpenPositionFromLiquiditySignal(
        Guid signalId,
        int quantityLots,
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        CancellationToken ct)
        => await Rule(async () => await portfolio.OpenPositionFromLiquiditySignalAsync(
            user.UserId, signalId, quantityLots <= 0 ? 1 : quantityLots, ct));

    public async Task<Guid> OpenPositionFromMomentumSignal(
        Guid signalId,
        int quantityLots,
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        CancellationToken ct)
        => await Rule(async () => await portfolio.OpenPositionFromMomentumSignalAsync(
            user.UserId, signalId, quantityLots <= 0 ? 1 : quantityLots, ct));

    public async Task<Guid> OpenPositionFromConfluence(
        Guid liquiditySignalId,
        Guid analysisSignalId,
        int quantityLots,
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        CancellationToken ct)
        => await Rule(async () => await portfolio.OpenPositionFromConfluenceAsync(
            user.UserId, liquiditySignalId, analysisSignalId, quantityLots <= 0 ? 1 : quantityLots, ct));

    public async Task<Guid> OpenPositionFromTradeScore(
        Guid scoreId,
        int quantityLots,
        [Service] ICurrentUserAccessor user,
        [Service] ITradeScoreRepository tradeScore,
        [Service] IPortfolioRepository portfolio,
        CancellationToken ct)
        => await Rule(async () => await portfolio.OpenPositionFromTradeScoreAsync(
            user.UserId, scoreId, quantityLots <= 0 ? 1 : quantityLots, tradeScore, ct));

    public async Task<bool> UpdateStopLoss(
        Guid positionId,
        decimal newStop,
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        CancellationToken ct)
    {
        await Rule(async () => { await portfolio.UpdateStopLossAsync(user.UserId, positionId, newStop, ct); return true; });
        return true;
    }

    public async Task<bool> ClosePosition(
        Guid positionId,
        decimal exitPrice,
        string closeReason,
        [Service] ICurrentUserAccessor user,
        [Service] IPortfolioRepository portfolio,
        CancellationToken ct)
    {
        var reason = string.IsNullOrWhiteSpace(closeReason) ? "manual" : closeReason;
        await portfolio.ClosePositionAsync(user.UserId, positionId, exitPrice, reason, ct);
        return true;
    }

    /// <summary>Fetches fresh LTP from Angel into market_ltp (works off-hours / weekends).</summary>
    public async Task<int> RefreshLtp(
        [Service] LtpPollService poller,
        CancellationToken ct)
        => await poller.PollOnceAsync(ct);

    public async Task<BacktestNoteRow> UpsertBacktestNote(
        BacktestNoteInput input,
        [Service] ICurrentUserAccessor user,
        [Service] IBacktestRepository backtest,
        CancellationToken ct)
    {
        var note = new BacktestNoteRow
        {
            Id = input.Id ?? Guid.Empty,
            UserId = user.UserId,
            InstrumentId = input.InstrumentId,
            Strategy = input.Strategy,
            Side = input.Side,
            SignalDate = input.SignalDate,
            EntryPrice = input.EntryPrice,
            InitialStopLoss = input.InitialStopLoss,
            TargetT1 = input.TargetT1,
            TargetT2 = input.TargetT2,
            TargetT3 = input.TargetT3,
            Result = input.Result,
            TargetLevel = input.TargetLevel,
            TargetHitPct = input.TargetHitPct,
            ExitPrice = input.ExitPrice,
            ExitDate = input.ExitDate,
            PnlPct = input.PnlPct,
            RMultiple = input.RMultiple,
            Notes = input.Notes ?? "",
            WouldTakeLive = input.WouldTakeLive,
            Source = "manual",
        };
        return await backtest.UpsertNoteAsync(note, ct);
    }

    public async Task<bool> DeleteBacktestNote(
        Guid noteId,
        [Service] ICurrentUserAccessor user,
        [Service] IBacktestRepository backtest,
        CancellationToken ct)
        => await backtest.DeleteNoteAsync(user.UserId, noteId, ct);

    public async Task<int> DeleteBacktests(
        string[]? strategies,
        bool autoOnly,
        [Service] ICurrentUserAccessor user,
        [Service] IBacktestRepository backtest,
        CancellationToken ct)
        => await backtest.DeleteBacktestsAsync(user.UserId, strategies, autoOnly, ct);

    public async Task<BacktestSymbolSummary> RunHistoricalBacktest(
        Guid instrumentId,
        string strategy,
        [Service] ICurrentUserAccessor user,
        [Service] BacktestService backtest,
        CancellationToken ct)
    {
        try
        {
            return await backtest.RunHistoricalAsync(user.UserId, instrumentId, strategy, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Always surface a readable message (not HotChocolate's "Unexpected Execution Error").
            throw new GraphQLException(
                ErrorBuilder.New()
                    .SetMessage(ex.Message)
                    .SetCode("BACKTEST_FAILED")
                    .SetExtension("strategy", strategy)
                    .Build());
        }
    }

    public async Task<int> ResolveSignalOutcomes(
        [Service] ICurrentUserAccessor user,
        [Service] Application.Outcomes.SignalOutcomeService outcomes,
        CancellationToken ct)
    {
        try
        {
            return await outcomes.ResolveOpenAsync(user.UserId, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<int> BackfillSignalOutcomes(
        [Service] ICurrentUserAccessor user,
        [Service] Application.Outcomes.SignalOutcomeService outcomes,
        CancellationToken ct)
    {
        try
        {
            return await outcomes.BackfillFromLiveAsync(user.UserId, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    /// <summary>Re-seed F&amp;O universe from Angel and refresh NSE tokens (Backtest stock list).</summary>
    public async Task<int> SyncUniverseTokens(
        [Service] TokenSyncService tokenSync,
        CancellationToken ct)
    {
        try
        {
            return await tokenSync.SyncUniverseTokensAsync(ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<OptionsIntradayRunRow> RunOptionsIntradayAnalysis(
        [Service] ICurrentUserAccessor user,
        [Service] Application.OptionsIntraday.OptionsIntradayService options,
        CancellationToken ct)
    {
        try
        {
            return await options.RunAsync(user.UserId, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<NiftyOrbRunRow> RunNiftyOrbAnalysis(
        [Service] ICurrentUserAccessor user,
        [Service] Application.IndexOptions.NiftyOrbService niftyOrb,
        CancellationToken ct)
    {
        try
        {
            return await niftyOrb.RunAsync(user.UserId, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }

    public async Task<int> MarkIndexOptionNotificationsRead(
        Guid[] ids,
        [Service] ICurrentUserAccessor user,
        [Service] Application.IndexOptions.IndexOptionNotificationService notifications,
        CancellationToken ct)
    {
        try
        {
            return await notifications.MarkReadAsync(user.UserId, ids, ct);
        }
        catch (Exception ex)
        {
            throw new GraphQLException(ex.Message);
        }
    }
}

public sealed class BacktestNoteInput
{
    public Guid? Id { get; set; }
    public Guid InstrumentId { get; set; }
    public string Strategy { get; set; } = "signals";
    public string Side { get; set; } = "buy";
    public DateOnly SignalDate { get; set; }
    public decimal EntryPrice { get; set; }
    public decimal InitialStopLoss { get; set; }
    public decimal? TargetT1 { get; set; }
    public decimal? TargetT2 { get; set; }
    public decimal? TargetT3 { get; set; }
    public string Result { get; set; } = "open";
    public string? TargetLevel { get; set; }
    public decimal? TargetHitPct { get; set; }
    public decimal? ExitPrice { get; set; }
    public DateOnly? ExitDate { get; set; }
    public decimal? PnlPct { get; set; }
    public decimal? RMultiple { get; set; }
    public string? Notes { get; set; }
    public bool? WouldTakeLive { get; set; }
}
