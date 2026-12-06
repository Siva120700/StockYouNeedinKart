import { AppThemeProvider } from "./theme";
import { BrowserRouter, Navigate, Route, Routes } from "react-router-dom";
import ZenPrimaryLayout from "./zen_components/layout/ZenPrimaryLayout";
import { ZenPrimaryLayoutProvider } from "./zen_components/layout/ZenPrimaryLayoutProvider";
import AnalyzeStockPage from "./modules/analyze-stock/AnalyzeStockPage";
import BreakoutPage from "./modules/breakout/BreakoutPage";
import ConfluencePage from "./modules/confluence/ConfluencePage";
import OptionsIntradayPage from "./modules/options-intraday/OptionsIntradayPage";
import IndexOptionsPage from "./modules/index-options/IndexOptionsPage";
import NewsPage from "./modules/news/NewsPage";
import OutcomesPage from "./modules/outcomes/OutcomesPage";
import SectorScopePage from "./modules/sector-scope/SectorScopePage";
import SectorIntelligencePage from "./modules/sector-rotation/SectorIntelligencePage";
import TradeScorePage from "./modules/trade-score/TradeScorePage";
import BacktestPage from "./pages/BacktestPage";
import LiquiditySignalsPage from "./pages/LiquiditySignalsPage";
import MomentumSignalsPage from "./pages/MomentumSignalsPage";
import SpikeScanPage from "./pages/SpikeScanPage";
import LtpPage from "./pages/LtpPage";
import PaperTradingPage from "./pages/PaperTradingPage";
import StrategyWalletsPage from "./pages/StrategyWalletsPage";
import CryptoWalletsPage from "./pages/CryptoWalletsPage";
import GammaWatchPage from "./pages/GammaWatchPage";
import PositionsPage from "./pages/PositionsPage";
import SignalsPage from "./pages/SignalsPage";
import { SHARE, ShareGate } from "./share";

const sharedRoutes = (
  <Routes>
    <Route path="/claude-test/fresh-cross" element={<StrategyWalletsPage key="fresh_cross" only="fresh_cross" />} />
    <Route path="/claude-test/smc" element={<StrategyWalletsPage key="smc" only="smc" />} />
    <Route path="/claude-test/hourly-cross" element={<StrategyWalletsPage key="hourly_cross" only="hourly_cross" />} />
    <Route path="/claude-test/gamma-watch" element={<GammaWatchPage />} />
    <Route path="/crypto/fresh-cross" element={<CryptoWalletsPage key="cf" strategy="crypto_fresh_cross" />} />
    <Route path="/crypto/smc" element={<CryptoWalletsPage key="cs" strategy="crypto_smc" />} />
    <Route path="/crypto/cross-15m" element={<CryptoWalletsPage key="c15" strategy="crypto_cross_15m" />} />
    <Route path="/crypto/fresh-retest" element={<CryptoWalletsPage key="cfr" strategy="crypto_fresh_retest" />} />
    <Route path="/crypto/cross-15m-retest" element={<CryptoWalletsPage key="c15r" strategy="crypto_cross_15m_retest" />} />
    <Route path="*" element={<Navigate to="/claude-test/fresh-cross" replace />} />
  </Routes>
);


export default function App() {
  return (
    <AppThemeProvider>
      <ShareGate>
      <BrowserRouter>
        <ZenPrimaryLayoutProvider>
          <ZenPrimaryLayout>
            {SHARE ? sharedRoutes : (
            <Routes>
              <Route path="/" element={<Navigate to="/ltp" replace />} />
              <Route path="/ltp" element={<LtpPage />} />
              <Route path="/sector-scope" element={<SectorScopePage />} />
              <Route path="/sector-rotation" element={<SectorIntelligencePage />} />
              <Route path="/analyze" element={<AnalyzeStockPage />} />
              <Route path="/news" element={<NewsPage />} />
              <Route path="/signals" element={<SignalsPage />} />
              <Route path="/liquidity" element={<LiquiditySignalsPage ruleset="classic" />} />
              <Route path="/liquidity-fresh" element={<LiquiditySignalsPage ruleset="fresh" />} />
              <Route path="/liquidity-v2" element={<LiquiditySignalsPage ruleset="v2" />} />
              <Route path="/momentum-v2" element={<MomentumSignalsPage ruleset="v2" />} />
              <Route path="/momentum-v3" element={<MomentumSignalsPage ruleset="v3" />} />
              <Route path="/spike-15m" element={<SpikeScanPage />} />
              <Route path="/confluence" element={<ConfluencePage />} />
              <Route path="/breakout" element={<BreakoutPage />} />
              <Route path="/trade-score" element={<TradeScorePage />} />
              <Route path="/accuracy" element={<OutcomesPage />} />
              <Route path="/options-intraday" element={<OptionsIntradayPage />} />
              <Route path="/index-options" element={<IndexOptionsPage />} />
              <Route path="/backtest" element={<BacktestPage />} />
              <Route path="/paper" element={<PaperTradingPage />} />
              <Route path="/wallets" element={<StrategyWalletsPage />} />
              <Route path="/claude-test/fresh-cross" element={<StrategyWalletsPage key="fresh_cross" only="fresh_cross" />} />
              <Route path="/claude-test/smc" element={<StrategyWalletsPage key="smc" only="smc" />} />
              <Route path="/crypto/fresh-cross" element={<CryptoWalletsPage key="cf" strategy="crypto_fresh_cross" />} />
              <Route path="/crypto/smc" element={<CryptoWalletsPage key="cs" strategy="crypto_smc" />} />
              <Route path="/crypto/fresh-retest" element={<CryptoWalletsPage key="cfr" strategy="crypto_fresh_retest" />} />
              <Route path="/crypto/cross-15m-retest" element={<CryptoWalletsPage key="c15r" strategy="crypto_cross_15m_retest" />} />
              <Route path="/crypto/cross-15m" element={<CryptoWalletsPage key="c15" strategy="crypto_cross_15m" />} />
              <Route path="/claude-test/hourly-cross" element={<StrategyWalletsPage key="hourly_cross" only="hourly_cross" />} />
              <Route path="/claude-test/gamma-watch" element={<GammaWatchPage />} />
              <Route path="/positions" element={<PositionsPage />} />
            </Routes>
            )}
          </ZenPrimaryLayout>
        </ZenPrimaryLayoutProvider>
      </BrowserRouter>
      </ShareGate>
    </AppThemeProvider>
  );
}
