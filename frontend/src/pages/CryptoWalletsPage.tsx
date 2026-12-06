import { useEffect, useMemo, useState } from "react";
import {
  Alert, Box, Button, Card, CardActionArea, CardContent, Chip, Paper, Stack, Tab, Tabs, Typography, alpha, useTheme,
} from "@mui/material";
import { ChartLineUp, CurrencyBtc, Lightning, MagnifyingGlass, Pulse, Wallet } from "@phosphor-icons/react";
import { gql } from "../api/client";
import PageFrame from "../zen_components/layout/PageFrame";
import { useZenPrimaryLayoutContext } from "../zen_components/layout/ZenPrimaryLayoutProvider";
import StockChartDialog, { type ChartLevels } from "../components/StockChartDialog";
import { Check, EquityChart, Grid, Money, SideChip, StockLink, Tile, inr, pct, tone, when } from "./StrategyWalletsPage";

type Pos = {
  id: number; strategy: string; leverage: number; symbol: string; side: string; entryTime: string; entry: number; stop: number;
  target: number; notional: number; margin: number; holdUntil: string; lastPrice: number | null; unrealized: number | null;
  exitTime: string | null; exit: number | null; exitReason: string | null; pnl: number | null;
};
type WalletView = {
  strategy: string; leverage: number; capital: number; equity: number; freeCash: number; marginUsed: number; realized: number;
  unrealized: number; returnPct: number; maxDrawdownPct: number; wins: number; losses: number;
  days: { date: string; equity: number; realized: number; opened: number; closed: number }[]; open: Pos[]; closed: Pos[];
};
type Signal = {
  id: number; symbol: string; side: string; signalTime: string; level: number; price: number; stop: number | null;
  target: number | null; oiOk: boolean | null; aggressionOk: boolean | null; volumeOk: boolean | null; buyShare: number | null;
  passed: boolean | null; verdict: string;
};
type ScanRow = {
  symbol: string; side: string; setup: string; price: number; trigger: number; distancePct: number; status: string;
  stop: number | null; target: number | null; stopPct: number | null; rewardRisk: number | null; note: string | null;
};
type Scan = { at: string; basedOn: string; coins: number; rows: ScanRow[] };
const SCAN = `query ($s: String!) { cryptoScan(strategy: $s) { at basedOn coins
  rows { symbol side setup price trigger distancePct status stop target stopPct rewardRisk note } } }`;

type View = { strategy: string; wallets: WalletView[]; signals: Signal[] };

const POS = "id strategy leverage symbol side entryTime entry stop target notional margin holdUntil lastPrice unrealized exitTime exit exitReason pnl";
const QUERY = `query ($s: String!) { cryptoWallets(strategy: $s) { strategy
  wallets { strategy leverage capital equity freeCash marginUsed realized unrealized returnPct maxDrawdownPct wins losses
    days { date equity realized opened closed } open { ${POS} } closed { ${POS} } }
  signals { id symbol side signalTime level price stop target oiOk aggressionOk volumeOk buyShare passed verdict } } }`;

const NAMES: Record<string, string> = {
  crypto_fresh_cross: "Fresh 2-day Cross", crypto_smc: "SMC", crypto_cross_15m: "1-hour Levels, 15-min Cross", crypto_fresh_retest: "Fresh Cross + Retest", crypto_cross_15m_retest: "1-hour Levels, 15-min Retest",
};
const COMMON = ["BTC ETH SOL XRP BNB DOGE ADA LINK AVAX LTC (Binance perpetuals)", "Paper only, 24/7", "Stop: tighter of strategy stop and 1%", "20% of equity as margin per trade",
  "Max loss at stop 2% of equity", "Fees 0.05% each way"];
const RULES: Record<string, string[]> = {
  crypto_fresh_cross: ["Both sides, no sector filter", "Enters the minute price crosses the 2-day level (UTC days)", "No order-flow filter (checks recorded)",
    "Target: 3/4/5-day average move", "Up to 20 days"],
  crypto_smc: ["SMC zone touched, then reclaimed", "Order flow must pass", "Skipped if structural stop > 2%", "Target 2R", "Up to 20 days"],
  crypto_fresh_retest: ["After the fresh cross, waits for price to touch the level again", "Enters on a 1-min close back beyond it",
    "Stop just past the retest low/high (0.3%–1%)", "Cancelled if price falls 1% through the level or no retest in 24h", "No order-flow filter (checks recorded)", "Up to 20 days"],
  crypto_cross_15m_retest: ["After the first 15-min close beyond the level, waits for a touch back", "Level from the last two 1-hour candles; enters on a 15-min close back beyond it",
    "Stop just past the retest low/high (0.3%–1%)", "Order flow must pass", "Needs 1.5 reward to risk", "Cancelled if 1% through the level or no retest in 24h", "Up to 5 days"],
  crypto_cross_15m: ["Level: high/low of the last two closed 1-hour candles, rebuilt each hour", "First 15-min close beyond it that hour", "Target: 3/4/5-hour average move", "Order flow must pass", "Needs 1.5 reward to risk", "Up to 5 days"],
};

/** Coin prices run from 0.00001 to 100,000 USDT. */
const cpx = (n: number | null | undefined) => {
  if (n == null) return "—";
  const d = n >= 100 ? 2 : n >= 1 ? 4 : n >= 0.01 ? 6 : 8;
  return n.toLocaleString("en-US", { minimumFractionDigits: d, maximumFractionDigits: d });
};
const coin = (s: string) => s.replace(/USDT$/, "");
const movePct = (p: Pos, to: number) => ((p.side === "buy" ? to / p.entry - 1 : 1 - to / p.entry) * 100);

function VerdictChip({ v }: { v: string }) {
  const entered = v.startsWith("entered");
  const label = entered ? v.replace("entered", "Entered").trim() : v.replace(/_/g, " ").replace(/^./, (c) => c.toUpperCase());
  return <Chip size="small" label={label} color={entered ? "success" : v === "flow_not_judged" ? "default" : "error"} variant={entered ? "filled" : "outlined"} />;
}

export default function CryptoWalletsPage({ strategy }: { strategy: string }) {
  const theme = useTheme();
  const { setTitle, setBreadcrumbs, setPageActions } = useZenPrimaryLayoutContext();
  const [view, setView] = useState<View | null>(null);
  const [lev, setLev] = useState(5);
  const [tab, setTab] = useState(0);
  const [error, setError] = useState<string | null>(null);
  const [updated, setUpdated] = useState<Date | null>(null);
  const [scan, setScan] = useState<Scan | null>(null);
  const [scanning, setScanning] = useState(false);
  const runScan = async () => {
    setScanning(true);
    setTab(4);
    try {
      setScan((await gql<{ cryptoScan: Scan }>(SCAN, { s: strategy })).cryptoScan);
      setError(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setScanning(false);
    }
  };
  const [chart, setChart] = useState<{ symbol: string; levels?: ChartLevels } | null>(null);

  useEffect(() => {
    setTitle(`Crypto · ${NAMES[strategy] ?? strategy}`);
    setBreadcrumbs([]);
    setPageActions([]);
    setScan(null);
    setTab(0);
    let alive = true;
    const load = async () => {
      try {
        const r = await gql<{ cryptoWallets: View }>(QUERY, { s: strategy });
        if (!alive) return;
        setView(r.cryptoWallets);
        setUpdated(new Date());
        setError(null);
      } catch (e) {
        if (alive) setError(e instanceof Error ? e.message : String(e));
      }
    };
    void load();
    const t = window.setInterval(load, 60_000);
    return () => { alive = false; window.clearInterval(t); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [strategy]);

  const w = view?.wallets.find((x) => x.leverage === lev);
  const openPos = (p: Pos) => setChart({ symbol: p.symbol, levels: { side: p.side, entry: p.entry, stop: p.stop, target: p.target } });
  const accent = theme.palette.primary.main;
  const today = useMemo(() => {
    const d = new Date();
    return view?.signals.filter((s) => new Date(s.signalTime).toDateString() === d.toDateString()) ?? [];
  }, [view]);

  const link = (symbol: string, levels?: ChartLevels) => <StockLink symbol={coin(symbol)} onOpen={() => setChart({ symbol, levels })} />;

  return (
    <PageFrame scroll>
      {error && <Alert severity="error">{error}</Alert>}

      <Paper elevation={1} sx={{
        p: 2.5, bgcolor: "background.paper", borderLeft: 4, borderLeftColor: "primary.main",
        backgroundImage: `linear-gradient(120deg, ${alpha(accent, theme.palette.mode === "dark" ? 0.16 : 0.1)} 0%, ${alpha(accent, 0)} 60%) !important`,
      }}>
        <Stack direction="row" spacing={1.5} alignItems="center" sx={{ mb: 1 }}>
          <CurrencyBtc size={28} weight="duotone" color={accent} />
          <Box>
            <Typography variant="h5">{NAMES[strategy]} · crypto</Typography>
            <Typography variant="body2" color="text.secondary">
              ₹1,00,000 paper wallet at 2x and at 5x, same signals. {updated ? `Updated ${updated.toLocaleTimeString("en-IN")}.` : "Loading…"}
            </Typography>
          </Box>
        </Stack>
        <Stack direction="row" flexWrap="wrap" useFlexGap spacing={0.75}>
          {[...(RULES[strategy] ?? []), ...COMMON].map((r) => <Chip key={r} size="small" label={r} variant="outlined" />)}
        </Stack>
      </Paper>

      {view && (
        <Stack direction={{ xs: "column", md: "row" }} spacing={1.5}>
          {view.wallets.map((x) => (
            <Card key={x.leverage} variant="outlined" sx={{ flex: 1, borderColor: x.leverage === lev ? "primary.main" : undefined, borderWidth: x.leverage === lev ? 2 : 1 }}>
              <CardActionArea onClick={() => setLev(x.leverage)}>
                <CardContent>
                  <Stack direction="row" justifyContent="space-between" alignItems="center">
                    <Typography variant="subtitle2" color="text.secondary">{x.leverage}x leverage wallet</Typography>
                    <Chip size="small" label={`${x.open.length} open`} />
                  </Stack>
                  <Typography variant="h5">{inr(x.equity)}</Typography>
                  <Typography variant="body2" sx={{ color: tone(x.returnPct) }}>
                    {pct(x.returnPct)} · {x.wins}W / {x.losses}L · max drawdown {x.maxDrawdownPct.toFixed(2)}%
                  </Typography>
                </CardContent>
              </CardActionArea>
            </Card>
          ))}
        </Stack>
      )}

      {w && (
        <Stack spacing={2}>
          <Stack direction="row" flexWrap="wrap" useFlexGap spacing={1.5}>
            <Tile label={`Equity (${w.leverage}x)`} icon={<Wallet size={16} />}><Typography variant="h6">{inr(w.equity)}</Typography></Tile>
            <Tile label="Realized" icon={<ChartLineUp size={16} />}><Money v={w.realized} size="h6" /></Tile>
            <Tile label="Open P&L" icon={<Pulse size={16} />}><Money v={w.unrealized} size="h6" /></Tile>
            <Tile label="Margin used" icon={<Lightning size={16} />} hint={<Typography variant="caption" color="text.secondary">Free {inr(w.freeCash)}</Typography>}>
              <Typography variant="h6">{inr(w.marginUsed)}</Typography>
            </Tile>
            <Tile label="Signals today" icon={<Lightning size={16} />} hint={<Typography variant="caption" color="text.secondary">{today.filter((s) => s.verdict.startsWith("entered")).length} entered</Typography>}>
              <Typography variant="h6">{today.length}</Typography>
            </Tile>
          </Stack>

          <Paper variant="outlined">
            <Tabs value={tab} onChange={(_, v) => setTab(v)} variant="scrollable" sx={{ px: 1, borderBottom: 1, borderColor: "divider" }}>
              <Tab label="Overview" />
              <Tab label={`Open positions (${w.open.length})`} />
              <Tab label={`Signals (${view?.signals.length ?? 0})`} />
              <Tab label={`Closed trades (${w.closed.length})`} />
              <Tab label={scan ? `Manual scan (${scan.rows.length})` : "Manual scan"} />
            </Tabs>
            <Box sx={{ p: 2 }}>
              {tab === 0 && (
                w.days.length ? <EquityChart days={w.days} capital={w.capital} />
                  : <Typography color="text.secondary">No trades yet. The engine checks every minute, day and night; the equity curve starts with the first trade.</Typography>
              )}
              {tab === 1 && (
                <Grid empty="No open positions."
                  head={["Coin", "Side", "Entered", "Entry", "Stop", "Target", "Last", "Exposure", "Margin", "Open P&L", "Exit by"]}
                  rows={w.open.map((p) => [
                    <StockLink key="s" symbol={coin(p.symbol)} onOpen={() => openPos(p)} />, <SideChip key="d" side={p.side} />, when(p.entryTime),
                    cpx(p.entry), cpx(p.stop), cpx(p.target), cpx(p.lastPrice), inr(p.notional), inr(p.margin),
                    <Stack key="u"><Money v={p.unrealized} />{p.lastPrice != null && <Typography variant="caption" sx={{ color: tone(movePct(p, p.lastPrice)) }}>{pct(movePct(p, p.lastPrice))} price</Typography>}</Stack>,
                    when(p.holdUntil),
                  ])} />
              )}
              {tab === 2 && (
                <Grid empty="No signals yet." max={560}
                  head={["Time", "Coin", "Side", "Level", "Price", "Stop", "Target", "OI · Aggr · Vol", "Buy share", "Result"]}
                  rows={(view?.signals ?? []).map((s) => [
                    when(s.signalTime), link(s.symbol, { side: s.side, entry: s.price, stop: s.stop, target: s.target, trigger: s.level }),
                    <SideChip key="d" side={s.side} />, cpx(s.level), cpx(s.price), cpx(s.stop), cpx(s.target),
                    <Stack key="c" direction="row" spacing={0.5}><Check ok={s.oiOk} label="OI build-up" /><Check ok={s.aggressionOk} label="Aggression (taker share)" /><Check ok={s.volumeOk} label="Volume vs normal" /></Stack>,
                    s.buyShare != null ? `${(s.buyShare * 100).toFixed(0)}%` : "—", <VerdictChip key="v" v={s.verdict} />,
                  ])} />
              )}
              {tab === 3 && (
                <Grid empty="No closed trades yet."
                  head={["Coin", "Side", "Entered", "Exited", "Entry", "Exit", "Why", "Exposure", "Result"]}
                  rows={w.closed.map((p) => [
                    <StockLink key="s" symbol={coin(p.symbol)} onOpen={() => openPos(p)} />, <SideChip key="d" side={p.side} />, when(p.entryTime), when(p.exitTime),
                    cpx(p.entry), cpx(p.exit), p.exitReason ?? "—", inr(p.notional), <Money key="p" v={p.pnl} />,
                  ])} />
              )}
              {tab === 4 && (
                <Stack spacing={1.5}>
                  <Stack direction={{ xs: "column", sm: "row" }} spacing={1.5} alignItems={{ sm: "center" }} justifyContent="space-between">
                    <Typography variant="body2" color="text.secondary">
                      {scan ? `Scanned ${new Date(scan.at).toLocaleTimeString("en-IN")} · ${scan.coins} coins · ${strategy.includes("15m") ? "levels from the last two closed 1-hour candles, rebuilt every hour" : `levels from daily candles up to ${scan.basedOn} (UTC)`}. Nearest to triggering first.`
                        : "Lists every coin's setup for this strategy right now, with live price and distance to the trigger. Read-only: nothing is traded."}
                    </Typography>
                    <Button variant="contained" startIcon={<MagnifyingGlass size={16} />} onClick={runScan} disabled={scanning} sx={{ flexShrink: 0 }}>
                      {scanning ? "Scanning…" : scan ? "Scan again" : "Scan now"}
                    </Button>
                  </Stack>
                  {scan && (
                    <Grid empty="No setups for this strategy today." max={620}
                      head={["Coin", "Side", "Setup", "Price", "Trigger", "To go", "Stop", "Target", "Stop %", "R:R", "Status"]}
                      rows={scan.rows.map((r) => [
                        link(r.symbol, { side: r.side, entry: r.trigger, stop: r.stop, target: r.target, trigger: r.trigger }),
                        <SideChip key="d" side={r.side} />, r.setup, cpx(r.price), cpx(r.trigger),
                        <Typography key="g" variant="body2" sx={{ color: r.distancePct < 0 ? "text.disabled" : r.distancePct < 0.5 ? "warning.main" : "text.primary", fontWeight: r.distancePct >= 0 && r.distancePct < 0.5 ? 700 : 400 }}>
                          {r.distancePct < 0 ? "through" : `${r.distancePct.toFixed(2)}%`}
                        </Typography>,
                        cpx(r.stop), cpx(r.target), r.stopPct != null ? `${r.stopPct.toFixed(2)}%` : "—",
                        r.rewardRisk != null ? r.rewardRisk.toFixed(2) : "—",
                        <Stack key="s"><Typography variant="body2">{r.status}</Typography>{r.note && <Typography variant="caption" color="error.main">{r.note}</Typography>}</Stack>,
                      ])} />
                  )}
                </Stack>
              )}
            </Box>
          </Paper>
          <Typography variant="caption" color="text.secondary">
            Paper trading only: no orders reach any exchange. Prices are Binance USDT-perpetual bid/ask; profit and loss is counted in rupees on the
            rupee exposure (no currency conversion). Stops and targets are checked against each minute's high and low; when both are hit in the same
            minute the stop is assumed. Funding payments are not counted.
          </Typography>
        </Stack>
      )}

      <StockChartDialog source="crypto" symbol={chart?.symbol ?? null} levels={chart?.levels} onClose={() => setChart(null)} />
    </PageFrame>
  );
}
