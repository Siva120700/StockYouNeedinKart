import { useEffect, useState } from "react";
import {
  Alert, Button, Chip, MenuItem, Paper, Stack, Table, TableBody, TableCell, TableHead, TableRow, TextField, Typography,
} from "@mui/material";
import { gql } from "../api/client";
import PageFrame from "../zen_components/layout/PageFrame";
import { useZenPrimaryLayoutContext } from "../zen_components/layout/ZenPrimaryLayoutProvider";

type Stats = {
  finalEquity: number; returnPct: number; maxDrawdownPct: number; trades: number; winRatePct: number;
  profitFactor: number; avgR: number; avgRCiLow: number; avgRCiHigh: number; charges: number;
};
type Trade = {
  symbol: string; entryTime: string; entryPrice: number; quantity: number; exitTime: string; exitPrice: number;
  reason: string; netPnl: number; rMultiple: number;
};
type Wallet = {
  strategy: string; startDate: string; cash: number; equity: number; lastTime: string | null; stats: Stats;
  positions: { symbol: string; entryTime: string; entryPrice: number; quantity: number; stop: number; target: number | null; lastPrice: number; unrealized: number }[];
  pending: { symbol: string; entry: number; stop: number; target: number | null }[];
  trades: Trade[];
};
type Backtest = { strategy: string; from: string; to: string; stats: Stats; niftyReturnPct: number | null; trades: Trade[] };

const STRATEGIES: [string, string][] = [
  ["signals", "Signals"], ["momentum_v2", "Momentum V2"], ["momentum_v3", "Momentum V3"], ["breakout", "Breakout"],
  ["signals_plus", "Signals Plus (proposed)"], ["trend_breakout", "Trend Breakout (proposed)"],
  ["trend_pullback", "Trend Pullback (proposed)"], ["momentum_rotation", "Momentum Rotation (proposed)"],
];
const label = (s: string) => STRATEGIES.find(([k]) => k === s)?.[1] ?? s;

const STATS = "stats { finalEquity returnPct maxDrawdownPct trades winRatePct profitFactor avgR avgRCiLow avgRCiHigh charges }";
const TRADES = "trades { symbol entryTime entryPrice quantity exitTime exitPrice reason netPnl rMultiple }";
const WALLET = `strategy startDate cash equity lastTime ${STATS} ${TRADES}
  positions { symbol entryTime entryPrice quantity stop target lastPrice unrealized }
  pending { symbol entry stop target }`;

const inr = (n: number) => n.toLocaleString("en-IN", { style: "currency", currency: "INR", maximumFractionDigits: 0 });
const num = (n: number | null) => (n == null ? "—" : n.toFixed(2));
const day = (s: string | null) => s?.slice(0, 10) ?? "—";

function Grid({ head, rows, empty }: { head: string[]; rows: (string | number)[][]; empty: string }) {
  if (rows.length === 0) return <Typography variant="body2" color="text.secondary">{empty}</Typography>;
  return (
    <Paper variant="outlined" sx={{ overflow: "auto", maxHeight: 360 }}>
      <Table size="small" stickyHeader>
        <TableHead><TableRow>{head.map((h) => <TableCell key={h}>{h}</TableCell>)}</TableRow></TableHead>
        <TableBody>
          {rows.map((r, i) => <TableRow key={i}>{r.map((c, j) => <TableCell key={j}>{c}</TableCell>)}</TableRow>)}
        </TableBody>
      </Table>
    </Paper>
  );
}

const tradeRows = (t: Trade[]) => [...t].reverse().slice(0, 200).map((x) => [
  x.symbol, day(x.entryTime), num(x.entryPrice), x.quantity, day(x.exitTime), num(x.exitPrice), x.reason, inr(x.netPnl), num(x.rMultiple),
]);
const TRADE_HEAD = ["Stock", "Entry", "Price", "Qty", "Exit", "Price out", "Reason", "Net P&L", "R"];

export default function PaperTradingPage() {
  const { setTitle, setBreadcrumbs, setPageActions } = useZenPrimaryLayoutContext();
  const [wallets, setWallets] = useState<Wallet[]>([]);
  const [strategy, setStrategy] = useState("momentum_rotation");
  const [from, setFrom] = useState("2025-01-01");
  const [to, setTo] = useState(() => new Date().toLocaleDateString("en-CA"));
  const [backtest, setBacktest] = useState<Backtest | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function act(fn: () => Promise<void>) {
    setBusy(true);
    setError(null);
    try { await fn(); } catch (e) { setError(e instanceof Error ? e.message : String(e)); } finally { setBusy(false); }
  }
  const load = async () => setWallets((await gql<{ paperWallets: Wallet[] }>(`{ paperWallets { ${WALLET} } }`)).paperWallets);

  useEffect(() => {
    setTitle("Paper Trading");
    setBreadcrumbs([]);
    setPageActions([]);
    void act(load);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const wallet = wallets.find((w) => w.strategy === strategy);

  function reset() {
    if (wallet && !window.confirm(`Restart ${label(strategy)} at ₹3,00,000? Its trade history will be lost.`)) return;
    void act(async () => {
      await gql("mutation ($s: String!) { resetPaperWallet(strategy: $s) { strategy } }", { s: strategy });
      await load();
    });
  }
  const advance = () => act(async () => {
    const r = await gql<{ advancePaperWallets: Wallet[] }>(`mutation { advancePaperWallets { ${WALLET} } }`);
    setWallets(r.advancePaperWallets);
  });
  const run = () => act(async () => {
    setBacktest(null);
    const r = await gql<{ runPaperBacktest: Backtest }>(
      `mutation ($s: String!, $f: LocalDate!, $t: LocalDate!) {
        runPaperBacktest(strategy: $s, from: $f, to: $t) { strategy from to niftyReturnPct ${STATS} ${TRADES} } }`,
      { s: strategy, f: from, t: to });
    setBacktest(r.runPaperBacktest);
  });

  return (
    <PageFrame scroll>
      <Alert severity="info">
        Simulated money: ₹3,00,000 per strategy, buy only. Orders decided at the close fill at the next open, after charges
        and slippage. Backtests use today's F&amp;O list, so past returns are flattered.
      </Alert>
      {error && <Alert severity="error">{error}</Alert>}
      <Typography variant="h6">Forward wallets</Typography>
      <Grid
        head={["Strategy", "Since", "Up to", "Equity", "Return", "Max DD", "Open", "Trades", "Win", "Avg R"]}
        rows={wallets.map((w) => [
          label(w.strategy), day(w.startDate), day(w.lastTime), inr(w.equity), `${num(w.stats.returnPct)}%`,
          `${num(w.stats.maxDrawdownPct)}%`, w.positions.length, w.stats.trades, `${w.stats.winRatePct}%`, num(w.stats.avgR),
        ])}
        empty="No wallet yet. Pick a strategy and start one."
      />
      <Stack direction="row" spacing={1.5} flexWrap="wrap" useFlexGap alignItems="center">
        <TextField select size="small" label="Strategy" value={strategy} onChange={(e) => setStrategy(e.target.value)} sx={{ minWidth: 240 }}>
          {STRATEGIES.map(([k, l]) => <MenuItem key={k} value={k}>{l}</MenuItem>)}
        </TextField>
        <Button variant="outlined" disabled={busy} onClick={reset}>{wallet ? "Restart wallet" : "Start wallet"}</Button>
        <Button variant="outlined" disabled={busy} onClick={() => void advance()}>Update wallets now</Button>
        <TextField size="small" type="date" label="From" value={from} onChange={(e) => setFrom(e.target.value)} InputLabelProps={{ shrink: true }} />
        <TextField size="small" type="date" label="To" value={to} onChange={(e) => setTo(e.target.value)} InputLabelProps={{ shrink: true }} />
        <Button variant="contained" disabled={busy || !from || !to} onClick={() => void run()}>{busy ? "Working…" : "Backtest"}</Button>
      </Stack>
      {backtest && (
        <Stack spacing={1}>
          <Typography variant="h6">Backtest: {label(backtest.strategy)}, {day(backtest.from)} to {day(backtest.to)}</Typography>
          <Stack direction="row" spacing={1} flexWrap="wrap" useFlexGap>
            {[
              `Final ${inr(backtest.stats.finalEquity)}`, `Return ${num(backtest.stats.returnPct)}%`,
              `Nifty ${num(backtest.niftyReturnPct)}%`, `Max drawdown ${num(backtest.stats.maxDrawdownPct)}%`,
              `${backtest.stats.trades} trades`, `Win ${backtest.stats.winRatePct}%`, `Profit factor ${num(backtest.stats.profitFactor)}`,
              `Avg R ${num(backtest.stats.avgR)} (95% CI ${num(backtest.stats.avgRCiLow)} to ${num(backtest.stats.avgRCiHigh)})`,
              `Charges ${inr(backtest.stats.charges)}`,
            ].map((t) => <Chip key={t} label={t} />)}
          </Stack>
          <Grid head={TRADE_HEAD} rows={tradeRows(backtest.trades)} empty="No closed trades." />
        </Stack>
      )}
      {wallet && (
        <Stack spacing={1}>
          <Typography variant="h6">{label(wallet.strategy)} wallet: cash {inr(wallet.cash)}</Typography>
          <Typography variant="subtitle2">Open positions</Typography>
          <Grid head={["Stock", "Entry", "Price", "Qty", "Stop", "Target", "Last", "Unrealised"]}
            rows={wallet.positions.map((p) => [p.symbol, day(p.entryTime), num(p.entryPrice), p.quantity, num(p.stop), num(p.target), num(p.lastPrice), inr(p.unrealized)])}
            empty="No open positions." />
          <Typography variant="subtitle2">Candidates for next open (best first; position limits apply)</Typography>
          <Grid head={["Stock", "Reference", "Stop", "Target"]}
            rows={wallet.pending.map((p) => [p.symbol, num(p.entry), num(p.stop), num(p.target)])} empty="None." />
          <Typography variant="subtitle2">Closed trades</Typography>
          <Grid head={TRADE_HEAD} rows={tradeRows(wallet.trades)} empty="No closed trades yet." />
        </Stack>
      )}
    </PageFrame>
  );
}
