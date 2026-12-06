import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import {
  Alert, Box, Button, Card, CardActionArea, CardContent, Chip, LinearProgress, Paper, Stack, Tab, Table, TableBody,
  TableCell, TableHead, TableRow, Tabs, Tooltip, Typography, alpha, useTheme,
} from "@mui/material";
import {
  ArrowDown, ArrowUp, ChartLineUp, CheckCircle, Lightning, MagnifyingGlass, MinusCircle, Pulse, Question, Wallet, XCircle,
} from "@phosphor-icons/react";
import { gql } from "../api/client";
import { SHARE } from "../share";
import PageFrame from "../zen_components/layout/PageFrame";
import { useZenPrimaryLayoutContext } from "../zen_components/layout/ZenPrimaryLayoutProvider";
import StockChartDialog, { type ChartLevels } from "../components/StockChartDialog";

type Day = {
  date: string; equity: number; cash: number; marginUsed: number; realizedToday: number; realized: number;
  unrealized: number; openPositions: number; opened: number; closed: number;
};
type Pos = {
  strategy: string; symbol: string; side: string; sector: string; entryTime: string; entry: number; stop: number; target: number;
  lots: number; lotSize: number; margin: number; lastPrice: number | null; unrealized: number | null; exitTime: string | null;
  exit: number | null; exitReason: string | null; pnl: number | null; passed: boolean | null;
  oiOk: boolean | null; aggressionOk: boolean | null; volumeOk: boolean | null; sectorOk: boolean | null;
  netPct: number | null; rulesVersion: number;
  basis: number; spot: number | null; equityStop: number; equityTarget: number; pnlAtStop: number; pnlAtTarget: number;
};
type Wallet = {
  strategy: string; capital: number; since: string | null; equity: number; cash: number; marginUsed: number; realized: number;
  unrealized: number; returnPct: number; maxDrawdownPct: number; wins: number; losses: number;
  signals: { total: number; passed: number; rejected: number; notJudged: number; inWallet: number; tooBig: number };
  days: Day[]; open: Pos[]; closed: Pos[]; today: Pos[];
};
type Setup = {
  setup: string; symbol: string; side: string; sector: string; sectorScore: number; lastClose: number; trigger: number;
  stop: number; target: number; stopPct: number; rewardRisk: number; howToEnter: string;
};
type Scan = { basedOn: string; sectors: { sector: string; score: number }[]; setups: Setup[] };

const POS = `strategy symbol side sector entryTime entry stop target lots lotSize margin lastPrice unrealized exitTime exit
  exitReason pnl passed oiOk aggressionOk volumeOk sectorOk netPct rulesVersion basis spot equityStop equityTarget pnlAtStop pnlAtTarget`;
const QUERY = `{ strategyWallets { strategy capital since equity cash marginUsed realized unrealized returnPct maxDrawdownPct wins losses
  signals { total passed rejected notJudged inWallet tooBig }
  days { date equity cash marginUsed realizedToday realized unrealized openPositions opened closed }
  open { ${POS} } closed { ${POS} } today { ${POS} } } }`;
const SCAN = `query ($s: String!) { claudeTestScan(strategy: $s) { basedOn sectors { sector score }
  setups { setup symbol side sector sectorScore lastClose trigger stop target stopPct rewardRisk howToEnter } } }`;

const NAMES: Record<string, string> = {
  fresh_cross: "Fresh 2-day Cross", smc: "SMC (2% stop)", hourly_cross: "Cross (15-min close)",
};
const RULES: Record<string, string[]> = {
  fresh_cross: ["Top 2 / bottom 2 sectors", "Enters the minute price crosses the 2-day level", "No order-flow filter (checks recorded)", "Skipped if stop > 2%",
    "Stop trails the last 2 closes", "Target: 3/4/5-day average move", "Up to 20 days"],
  smc: ["Top 2 / bottom 2 sectors", "SMC zone touched, then reclaimed", "Order flow must pass", "Skipped if stop > 2%",
    "Target 2R", "Up to 20 days"],
  hourly_cross: ["Any sector whose 15-min move agrees", "First 15-min close beyond the 2-day level", "Order flow must pass",
    "Stop: tighter of 1% and 2-day level", "Needs 1.5 reward to risk", "Up to 5 days"],
};

export const inr = (n: number | null | undefined, sign = false) => {
  if (n == null) return "—";
  const s = Math.abs(n).toLocaleString("en-IN", { style: "currency", currency: "INR", maximumFractionDigits: 0 });
  return sign ? `${n > 0 ? "+" : n < 0 ? "−" : ""}${s}` : (n < 0 ? `−${s}` : s);
};
const px = (n: number | null | undefined) =>
  (n == null ? "—" : n.toLocaleString("en-IN", { minimumFractionDigits: 2, maximumFractionDigits: 2 }));
export const pct = (n: number) => `${n > 0 ? "+" : n < 0 ? "−" : ""}${Math.abs(n).toFixed(2)}%`;
export const when = (s: string | null) =>
  s ? new Date(s).toLocaleString("en-IN", { day: "2-digit", month: "short", hour: "2-digit", minute: "2-digit" }) : "—";
export const tone = (n: number | null | undefined) => (n == null || n === 0 ? "text.primary" : n > 0 ? "success.main" : "error.main");
const setupName = (s: string) => s.replace("smc_", "SMC ").replace("hourly_cross", "15-min cross").replace("fresh_cross", "fresh cross").replace(/_/g, " ");

function marketOpen(now = new Date()) {
  const ist = new Date(now.getTime() + (330 + now.getTimezoneOffset()) * 60000);
  const m = ist.getHours() * 60 + ist.getMinutes();
  return ist.getDay() > 0 && ist.getDay() < 6 && m >= 555 && m < 930;
}

/** Signed money with an arrow, so gain and loss never depend on colour alone. */
export function Money({ v, size = "body2", strong = false }: { v: number | null | undefined; size?: "body2" | "h5" | "h6"; strong?: boolean }) {
  if (v == null) return <Typography variant={size}>—</Typography>;
  const Icon = v > 0 ? ArrowUp : v < 0 ? ArrowDown : null;
  return (
    <Stack direction="row" spacing={0.25} alignItems="center" sx={{ color: tone(v), whiteSpace: "nowrap" }}>
      {Icon && <Icon size={size === "body2" ? 12 : 18} weight="bold" />}
      <Typography variant={size} fontWeight={strong ? 700 : 600} color="inherit">{inr(v, true)}</Typography>
    </Stack>
  );
}

export function SideChip({ side }: { side: string }) {
  const buy = side.toLowerCase() === "buy";
  return <Chip size="small" label={buy ? "BUY" : "SELL"} color={buy ? "success" : "error"} variant="outlined" sx={{ minWidth: 56 }} />;
}

export function Check({ ok, label }: { ok: boolean | null; label: string }) {
  const theme = useTheme();
  const [Icon, color, text] = ok == null ? [Question, theme.palette.text.disabled, "not enough data"]
    : ok ? [CheckCircle, theme.palette.success.main, "pass"] : [XCircle, theme.palette.error.main, "fail"];
  return (
    <Tooltip title={`${label}: ${text}`}>
      <Box component="span" sx={{ display: "inline-flex", color }}><Icon size={18} weight="fill" /></Box>
    </Tooltip>
  );
}

function Verdict({ p }: { p: Pos }) {
  if (p.passed == null) return <Chip size="small" icon={<MinusCircle size={14} />} label="Not judged" variant="outlined" />;
  return p.passed
    ? <Chip size="small" icon={<CheckCircle size={14} weight="fill" />} label="Passed" color="success" />
    : <Chip size="small" icon={<XCircle size={14} weight="fill" />} label="Rejected" color="error" variant="outlined" />;
}

export function Tile({ label, icon, children, hint }: { label: string; icon: ReactNode; children: ReactNode; hint?: ReactNode }) {
  return (
    <Paper elevation={1} sx={{ p: { xs: 1.5, sm: 2 }, flex: { xs: "1 1 calc(50% - 12px)", sm: "1 1 180px" }, minWidth: { xs: 0, sm: 180 }, "& .MuiTypography-h5": { fontSize: { xs: "1.15rem", sm: undefined } } }}>
      <Stack direction="row" spacing={1} alignItems="center" sx={{ color: "text.secondary", mb: 0.75 }}>
        {icon}
        <Typography variant="caption" fontWeight={600} sx={{ textTransform: "uppercase", letterSpacing: "0.05em" }}>{label}</Typography>
      </Stack>
      {children}
      {hint && <Box sx={{ mt: 0.5 }}>{hint}</Box>}
    </Paper>
  );
}

export function Grid({ head, rows, empty, max = 460 }: { head: string[]; rows: ReactNode[][]; empty: string; max?: number }) {
  if (rows.length === 0) {
    return (
      <Paper variant="outlined" sx={{ p: 4, textAlign: "center" }}>
        <Typography variant="body2" color="text.secondary">{empty}</Typography>
      </Paper>
    );
  }
  return (
    <Paper variant="outlined" sx={{ overflow: "auto", maxHeight: max, WebkitOverflowScrolling: "touch" }}>
      <Table size="small" stickyHeader sx={{ "& td, & th": { px: { xs: 1, sm: 2 }, fontSize: { xs: "0.78rem", sm: undefined } } }}>
        <TableHead><TableRow>{head.map((h) => <TableCell key={h}>{h}</TableCell>)}</TableRow></TableHead>
        <TableBody>{rows.map((r, i) => <TableRow key={i} hover>{r.map((c, j) => <TableCell key={j}>{c}</TableCell>)}</TableRow>)}</TableBody>
      </Table>
    </Paper>
  );
}

/** Equity by day: one series, dashed reference at the starting capital, crosshair with a tooltip. */
export function EquityChart({ days, capital }: { days: { date: string; equity: number }[]; capital: number }) {
  const theme = useTheme();
  const box = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(640);
  const [hover, setHover] = useState<number | null>(null);
  useEffect(() => {
    const el = box.current;
    if (!el) return;
    const ro = new ResizeObserver(([e]) => setWidth(Math.max(320, e.contentRect.width)));
    ro.observe(el);
    return () => ro.disconnect();
  }, []);
  const H = 240, L = 78, R = 16, T = 14, B = 28;
  const pts = [{ date: "Start", equity: capital }, ...days.map((d) => ({ date: d.date, equity: d.equity }))];
  const vals = pts.map((p) => p.equity);
  const pad = Math.max(1500, (Math.max(...vals) - Math.min(...vals)) * 0.2);
  const lo = Math.min(...vals, capital) - pad, hi = Math.max(...vals, capital) + pad;
  const x = (i: number) => L + (pts.length === 1 ? (width - L - R) / 2 : (i / (pts.length - 1)) * (width - L - R));
  const y = (v: number) => T + (1 - (v - lo) / (hi - lo)) * (H - T - B);
  const ticks = [lo + pad / 2, (lo + hi) / 2, hi - pad / 2];
  const line = pts.map((p, i) => `${i ? "L" : "M"}${x(i).toFixed(1)},${y(p.equity).toFixed(1)}`).join("");
  const last = pts[pts.length - 1].equity;
  const mark = last >= capital ? theme.palette.success.main : theme.palette.error.main;
  const area = `${line}L${x(pts.length - 1).toFixed(1)},${(H - B).toFixed(1)}L${x(0).toFixed(1)},${(H - B).toFixed(1)}Z`;
  const ink = theme.palette.text.secondary, grid = theme.palette.divider;
  const h = hover == null ? null : pts[hover];
  return (
    <Box ref={box} sx={{ position: "relative" }}>
      <svg width={width} height={H} role="img" aria-label="Wallet equity by day" onMouseLeave={() => setHover(null)}
        onMouseMove={(e) => {
          const r = (e.currentTarget as SVGSVGElement).getBoundingClientRect();
          const i = Math.round(((e.clientX - r.left - L) / Math.max(1, width - L - R)) * (pts.length - 1));
          setHover(Math.min(pts.length - 1, Math.max(0, i)));
        }}>
        <defs>
          <linearGradient id="eqfill" x1="0" x2="0" y1="0" y2="1">
            <stop offset="0%" stopColor={mark} stopOpacity={0.22} />
            <stop offset="100%" stopColor={mark} stopOpacity={0} />
          </linearGradient>
        </defs>
        {ticks.map((t) => (
          <g key={t}>
            <line x1={L} x2={width - R} y1={y(t)} y2={y(t)} stroke={grid} strokeWidth={1} />
            <text x={L - 8} y={y(t) + 4} textAnchor="end" fontSize={11} fill={ink}>{inr(t)}</text>
          </g>
        ))}
        <line x1={L} x2={width - R} y1={y(capital)} y2={y(capital)} stroke={ink} strokeDasharray="4 4" strokeWidth={1} />
        <text x={width - R} y={y(capital) - 6} textAnchor="end" fontSize={10} fill={ink}>Start {inr(capital)}</text>
        {pts.length > 1 && <path d={area} fill="url(#eqfill)" />}
        <path d={line} fill="none" stroke={mark} strokeWidth={2} strokeLinejoin="round" />
        {pts.length <= 40 && pts.map((p, i) => (
          <circle key={i} cx={x(i)} cy={y(p.equity)} r={4} fill={mark} stroke={theme.palette.background.paper} strokeWidth={2} />
        ))}
        <text x={L} y={H - 8} fontSize={11} fill={ink}>{pts[0].date}</text>
        <text x={width - R} y={H - 8} fontSize={11} fill={ink} textAnchor="end">{pts[pts.length - 1].date}</text>
        {h && hover != null && (
          <g>
            <line x1={x(hover)} x2={x(hover)} y1={T} y2={H - B} stroke={ink} strokeWidth={1} />
            <circle cx={x(hover)} cy={y(h.equity)} r={5} fill={mark} stroke={theme.palette.background.paper} strokeWidth={2} />
          </g>
        )}
      </svg>
      {h && hover != null && (
        <Paper elevation={3} sx={{ position: "absolute", top: 4, px: 1.25, py: 0.75, pointerEvents: "none", left: Math.min(width - 190, Math.max(0, x(hover) + 12)) }}>
          <Typography variant="caption" color="text.secondary">{h.date}</Typography>
          <Typography variant="body2" fontWeight={700}>{inr(h.equity)}</Typography>
          <Typography variant="caption" sx={{ color: tone(h.equity - capital) }}>{pct((h.equity / capital - 1) * 100)} since start</Typography>
        </Paper>
      )}
    </Box>
  );
}

/** An exit level: the equity price, how far the equity price still has to go, and the rupee result there. */
function Level({ level, now, pnl, kind }: { level: number; now: number | null; pnl: number; kind: "stop" | "target" }) {
  const away = now ? Math.abs(level / now - 1) * 100 : null;
  return (
    <Stack spacing={0.25}>
      <Typography variant="body2" fontWeight={600}>{px(level)}</Typography>
      {away != null && <Typography variant="caption" color="text.secondary">{away.toFixed(2)}% away</Typography>}
      <Typography variant="caption" fontWeight={600} sx={{ color: kind === "stop" ? "error.main" : "success.main" }}>
        {kind === "stop" ? "Loss" : "Gain"} {inr(pnl, true)}
      </Typography>
    </Stack>
  );
}

/** Stock name that opens the chart window. */
export function StockLink({ symbol, onOpen }: { symbol: string; onOpen: () => void }) {
  return (
    <Box component="button" type="button" onClick={onOpen} title={`Open ${symbol} chart`}
      sx={{ all: "unset", cursor: "pointer", fontWeight: 700, color: "primary.main", borderBottom: "1px dashed", borderColor: "primary.main",
        "&:hover": { opacity: 0.8 }, "&:focus-visible": { outline: "2px solid", outlineColor: "primary.main", outlineOffset: 2 } }}>
      {symbol}
    </Box>
  );
}

const checks = (p: Pos) => (
  <Stack direction="row" spacing={0.5}>
    <Check ok={p.oiOk} label="OI build-up" /><Check ok={p.aggressionOk} label="Aggression" />
    <Check ok={p.volumeOk} label="Volume vs normal" /><Check ok={p.sectorOk} label="Sector agrees" />
  </Stack>
);

/** With `only`, the page shows that one strategy; without it, all three side by side. */
export default function StrategyWalletsPage({ only }: { only?: string }) {
  const theme = useTheme();
  const { setTitle, setBreadcrumbs, setPageActions } = useZenPrimaryLayoutContext();
  const [wallets, setWallets] = useState<Wallet[]>([]);
  const [chosen, setPick] = useState("hourly_cross");
  const pick = only ?? chosen;
  const [tab, setTab] = useState(0);
  const [error, setError] = useState<string | null>(null);
  const [updated, setUpdated] = useState<Date | null>(null);
  const [scan, setScan] = useState<Scan | null>(null);
  const [scanning, setScanning] = useState(false);
  // ?chart=SYMBOL in the address opens that stock's chart, so a chart can be linked to directly.
  const [chart, setChart] = useState<{ symbol: string; levels?: ChartLevels } | null>(() => {
    const c = new URLSearchParams(window.location.search).get("chart");
    return c ? { symbol: c.toUpperCase() } : null;
  });
  // The chart shows cash candles, so it gets the trade's equity levels (futures level minus the entry basis).
  const openPos = (p: Pos) => setChart({ symbol: p.symbol, levels: {
    side: p.side, entry: p.entry - (p.basis ?? 0), stop: p.equityStop ?? p.stop, target: p.equityTarget ?? p.target } });
  const live = marketOpen(updated ?? new Date());

  useEffect(() => {
    setTitle(only ? `Claude Test · ${NAMES[only] ?? only}` : "Strategy Wallets");
    setBreadcrumbs([]);
    setPageActions([]);
    setScan(null);
    setTab(0);
    let alive = true;
    const load = async () => {
      try {
        const r = await gql<{ strategyWallets: Wallet[] }>(QUERY);
        if (!alive) return;
        setWallets(r.strategyWallets);
        setUpdated(new Date());
        setError(null);
      } catch (e) {
        if (alive) setError(e instanceof Error ? e.message : String(e));
      }
    };
    void load();
    // The recorder rewrites today's row every minute during market hours.
    const t = window.setInterval(load, 10_000); // open trades are re-priced from the live feed every 10 s
    return () => { alive = false; window.clearInterval(t); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [only]);

  const runScan = async (s: string) => {
    setScanning(true);
    try {
      setScan((await gql<{ claudeTestScan: Scan }>(SCAN, { s })).claudeTestScan);
      setTab(4);
      setError(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setScanning(false);
    }
  };

  const w = wallets.find((x) => x.strategy === pick);
  const dayRows = useMemo(
    () => (w ? w.days.map((d, i) => ({ d, change: d.equity - (i ? w.days[i - 1].equity : w.capital) })).reverse() : []), [w]);
  const todayChange = (x: Wallet) =>
    x.days.length ? x.days[x.days.length - 1].equity - (x.days.length > 1 ? x.days[x.days.length - 2].equity : x.capital) : 0;
  const accent = theme.palette.primary.main;

  return (
    <PageFrame scroll>
      {error && <Alert severity="error">{error}</Alert>}

      {!only && (
        <Stack direction={{ xs: "column", md: "row" }} spacing={1.5}>
          {wallets.map((x) => (
            <Card key={x.strategy} variant="outlined" sx={{ flex: 1, borderColor: x.strategy === pick ? "primary.main" : undefined, borderWidth: x.strategy === pick ? 2 : 1 }}>
              <CardActionArea onClick={() => setPick(x.strategy)}>
                <CardContent>
                  <Typography variant="subtitle2" color="text.secondary">{NAMES[x.strategy] ?? x.strategy}</Typography>
                  <Typography variant="h5">{inr(x.equity)}</Typography>
                  <Typography variant="body2" sx={{ color: tone(x.returnPct) }}>{pct(x.returnPct)} · today {inr(todayChange(x), true)}</Typography>
                </CardContent>
              </CardActionArea>
            </Card>
          ))}
        </Stack>
      )}

      {w && (
        <Stack spacing={2}>
          <Paper elevation={1} sx={{
            p: 2.5,
            bgcolor: "background.paper",
            // Tint over the card colour (not a blend towards a fixed colour), so text keeps its contrast in both themes.
            backgroundImage: `linear-gradient(120deg, ${alpha(accent, theme.palette.mode === "dark" ? 0.16 : 0.1)} 0%, ${alpha(accent, 0)} 60%) !important`,
            borderLeft: 4,
            borderLeftColor: "primary.main",
          }}>
            <Stack direction={{ xs: "column", md: "row" }} spacing={2} justifyContent="space-between" alignItems={{ md: "center" }}>
              <Box>
                <Stack direction="row" spacing={1.25} alignItems="center" flexWrap="wrap" useFlexGap>
                  <Typography variant="h5">{NAMES[w.strategy] ?? w.strategy}</Typography>
                  <Chip size="small" variant="outlined" label={live ? "Live" : "Market closed"}
                    icon={<Box component="span" sx={{ width: 8, height: 8, borderRadius: "50%", bgcolor: live ? "success.main" : "text.disabled", ml: "8px !important" }} />} />
                  <Chip size="small" label="Paper money" variant="outlined" />
                </Stack>
                <Stack direction="row" spacing={0.75} flexWrap="wrap" useFlexGap sx={{ mt: 1.25 }}>
                  {(RULES[w.strategy] ?? []).map((r) => (
                    <Chip key={r} size="small" label={r} variant="outlined" sx={{ borderColor: alpha(accent, 0.45), color: "text.primary", fontWeight: 500 }} />
                  ))}
                </Stack>
              </Box>
              <Stack spacing={0.75} alignItems={{ md: "flex-end" }}>
                {!SHARE && <Button variant="contained" startIcon={<MagnifyingGlass size={16} />} disabled={scanning} onClick={() => void runScan(w.strategy)}>
                  {scanning ? "Scanning…" : "Scan now"}
                </Button>}
                <Typography variant="caption" color="text.secondary">
                  Since {w.since ?? "first live day"}
                  {updated ? ` · refreshed ${updated.toLocaleTimeString("en-IN", { hour: "2-digit", minute: "2-digit" })}` : ""}
                </Typography>
              </Stack>
            </Stack>
          </Paper>

          <Stack direction="row" spacing={1.5} flexWrap="wrap" useFlexGap>
            <Tile label="Equity" icon={<Wallet size={16} />}
              hint={<Typography variant="caption" sx={{ color: tone(w.returnPct) }}>{pct(w.returnPct)} since start</Typography>}>
              <Typography variant="h5">{inr(w.equity)}</Typography>
            </Tile>
            <Tile label="Today" icon={<Pulse size={16} />}
              hint={<Typography variant="caption" color="text.secondary">realised {inr(w.days.at(-1)?.realizedToday ?? 0, true)}</Typography>}>
              <Money v={todayChange(w)} size="h5" strong />
            </Tile>
            <Tile label="Realised" icon={<ChartLineUp size={16} />}
              hint={<Stack direction="row" spacing={0.5} alignItems="center"><Typography variant="caption" color="text.secondary">open P&amp;L</Typography><Money v={w.unrealized} /></Stack>}>
              <Money v={w.realized} size="h5" strong />
            </Tile>
            <Tile label="Free cash" icon={<Wallet size={16} />}
              hint={<>
                <LinearProgress variant="determinate" value={Math.min(100, (w.marginUsed / Math.max(1, w.equity)) * 100)} sx={{ height: 6, borderRadius: 3, my: 0.5 }} />
                <Typography variant="caption" color="text.secondary">margin used {inr(w.marginUsed)}</Typography>
              </>}>
              <Typography variant="h5">{inr(w.cash)}</Typography>
            </Tile>
            <Tile label="Trades" icon={<Lightning size={16} />}
              hint={<Typography variant="caption" color="text.secondary">max drawdown {w.maxDrawdownPct.toFixed(2)}%</Typography>}>
              <Typography variant="h6" sx={{ whiteSpace: { sm: "nowrap" }, fontSize: { xs: "1rem", sm: undefined } }}>{w.open.length} open · {w.wins}W / {w.losses}L</Typography>
            </Tile>
            <Tile label="Signals" icon={<Pulse size={16} />}
              hint={<Typography variant="caption" color="text.secondary">{w.signals.inWallet} in wallet · {w.signals.tooBig} too big · {w.signals.notJudged} not judged</Typography>}>
              <Stack direction="row" spacing={1} alignItems="baseline">
                <Typography variant="h5">{w.signals.total}</Typography>
                <Typography variant="caption" color="success.main">{w.signals.passed} passed</Typography>
                <Typography variant="caption" color="error.main">{w.signals.rejected} rejected</Typography>
              </Stack>
            </Tile>
          </Stack>

          <Paper elevation={1} sx={{ overflow: "hidden" }}>
            <Tabs value={tab} onChange={(_, v) => setTab(v)} variant="scrollable" sx={{ px: 1.5, borderBottom: 1, borderColor: "divider" }}>
              <Tab label="Overview" />
              <Tab label={`Open positions (${w.open.length})`} />
              <Tab label={`Today's signals (${w.today.length})`} />
              <Tab label={`Closed trades (${w.closed.length})`} />
              {!SHARE && <Tab label={`Manual scan${scan ? ` (${scan.setups.length})` : ""}`} />}
            </Tabs>
            <Box sx={{ p: 2 }}>
              {tab === 0 && (
                <Stack spacing={2}>
                  <Typography variant="subtitle2">Equity by day</Typography>
                  {w.days.length === 0
                    ? <Typography variant="body2" color="text.secondary">No trading day recorded yet.</Typography>
                    : <EquityChart days={w.days} capital={w.capital} />}
                  <Typography variant="subtitle2">Day by day</Typography>
                  <Grid
                    head={["Date", "Equity", "Day change", "Realised", "Open P&L", "Margin used", "Free cash", "Open", "Opened", "Closed"]}
                    rows={dayRows.map(({ d, change }) => [
                      d.date, <b key="e">{inr(d.equity)}</b>, <Money key="c" v={change} />, <Money key="r" v={d.realizedToday} />,
                      <Money key="u" v={d.unrealized} />, inr(d.marginUsed), inr(d.cash), d.openPositions, d.opened, d.closed,
                    ])}
                    empty="No days yet."
                  />
                </Stack>
              )}
              {tab === 1 && (
                <Grid
                  head={["Stock", "Side", "Entry (future)", "Equity now", "Stop loss (equity)", "Target (equity)", "Lots", "Margin", "Last (future)", "Open P&L"]}
                  rows={w.open.map((p) => [
                    <Stack key="s"><StockLink symbol={p.symbol} onOpen={() => openPos(p)} /><Typography variant="caption" color="text.secondary">{p.sector.replace("NIFTY", "") || "—"}</Typography></Stack>,
                    <SideChip key="d" side={p.side} />,
                    <Stack key="e"><Typography variant="body2">{px(p.entry)}</Typography><Typography variant="caption" color="text.secondary">{when(p.entryTime)}</Typography></Stack>,
                    px(p.spot),
                    <Level key="st" level={p.equityStop} now={p.spot} pnl={p.pnlAtStop} kind="stop" />,
                    <Level key="tg" level={p.equityTarget} now={p.spot} pnl={p.pnlAtTarget} kind="target" />,
                    `${p.lots} × ${p.lotSize}`, inr(p.margin), px(p.lastPrice),
                    <Money key="u" v={p.unrealized} />,
                  ])}
                  empty="No open positions."
                />
              )}
              {tab === 2 && (
                <Grid
                  head={["Time", "Stock", "Side", "Setup", "Entry", "Stop", "Target", "OI · Aggr · Vol · Sector", "Order flow", "Wallet", "Status"]}
                  rows={w.today.map((p) => [
                    when(p.entryTime), <StockLink key="s" symbol={p.symbol} onOpen={() => openPos(p)} />, <SideChip key="d" side={p.side} />, setupName(p.strategy),
                    px(p.entry), px(p.stop), px(p.target), checks(p), <Verdict key="v" p={p} />,
                    p.lots > 0
                      ? <Chip key="w" size="small" color="primary" label={`${p.lots} lot${p.lots > 1 ? "s" : ""}`} />
                      : <Typography key="w" variant="caption" color="text.secondary">—</Typography>,
                    <Chip key="x" size="small" variant="outlined"
                      label={p.exitReason ? `${p.exitReason}${p.netPct != null ? ` ${pct(p.netPct)}` : ""}` : "open"} />,
                  ])}
                  empty="No signals today."
                />
              )}
              {tab === 3 && (
                <Grid
                  head={["Stock", "Side", "Setup", "Entry time", "Entry", "Exit time", "Exit", "Reason", "Lots", "P&L"]}
                  rows={w.closed.map((p) => [
                    <StockLink key="s" symbol={p.symbol} onOpen={() => openPos(p)} />, <SideChip key="d" side={p.side} />, setupName(p.strategy), when(p.entryTime),
                    px(p.entry), when(p.exitTime), px(p.exit), p.exitReason ?? "—", `${p.lots} × ${p.lotSize}`, <Money key="p" v={p.pnl} />,
                  ])}
                  empty="No closed trades yet."
                />
              )}
              {tab === 4 && (!scan
                ? (
                  <Stack spacing={1.5} alignItems="flex-start">
                    <Typography variant="body2" color="text.secondary">
                      See today's watchlist for this strategy: trigger, stop, target and reward to risk.
                    </Typography>
                    <Button variant="outlined" startIcon={<MagnifyingGlass size={16} />} disabled={scanning} onClick={() => void runScan(w.strategy)}>
                      {scanning ? "Scanning…" : "Scan now"}
                    </Button>
                  </Stack>
                )
                : (
                  <Stack spacing={1.5}>
                    <Typography variant="body2" color="text.secondary">
                      From the session of <b>{scan.basedOn}</b>. Cash prices; for futures add the premium to every level.
                      Levels assume a fill at the trigger. Nothing is ordered.
                    </Typography>
                    {w.strategy !== "hourly_cross" && (
                      <Stack direction="row" spacing={0.75} flexWrap="wrap" useFlexGap>
                        {scan.sectors.map((s, i) => {
                          const edge = i < 2 ? "success" : i >= scan.sectors.length - 2 ? "error" : "default";
                          return <Chip key={s.sector} size="small" label={`${s.sector.replace("NIFTY", "")} ${s.score}`}
                            color={edge} variant={edge === "default" ? "outlined" : "filled"} />;
                        })}
                      </Stack>
                    )}
                    <Grid
                      head={["Stock", "Side", "Setup", "Sector", "Last close", "Trigger", "Stop", "Stop %", "Target", "R:R", "How to enter"]}
                      rows={scan.setups.map((x) => [
                        <StockLink key="s" symbol={x.symbol} onOpen={() => setChart({ symbol: x.symbol, levels: { side: x.side, trigger: x.trigger, stop: x.stop, target: x.target } })} />, <SideChip key="d" side={x.side} />, setupName(x.setup),
                        x.sector.replace("NIFTY", "") || "—", px(x.lastClose), <b key="t">{px(x.trigger)}</b>, px(x.stop),
                        `${x.stopPct.toFixed(2)}%`, px(x.target),
                        <Chip key="r" size="small" label={x.rewardRisk.toFixed(2)} color={x.rewardRisk >= 1.5 ? "success" : "default"} variant="outlined" />,
                        <Typography key="h" variant="caption" color="text.secondary">{x.howToEnter}</Typography>,
                      ])}
                      empty="No setups for this strategy today."
                      max={560}
                    />
                  </Stack>
                ))}
            </Box>
          </Paper>

          <Typography variant="caption" color="text.secondary">
            Paper money only: each wallet starts with ₹3,00,000 and no orders are placed. A trade enters the wallet as one lot when its 18% margin
            fits in free cash (no risk-per-trade cap) and, for SMC and the 15-min cross, passes order flow. Live
            futures bid/ask; charges deducted.
          </Typography>
        </Stack>
      )}
      <StockChartDialog symbol={chart?.symbol ?? null} levels={chart?.levels} onClose={() => setChart(null)} />
    </PageFrame>
  );
}
