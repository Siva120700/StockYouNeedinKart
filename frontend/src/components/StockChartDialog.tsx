import { useEffect, useRef, useState } from "react";
import {
  Alert, Box, Dialog, DialogContent, DialogTitle, IconButton, Stack, ToggleButton, ToggleButtonGroup, Typography, alpha, useTheme,
} from "@mui/material";
import { X } from "@phosphor-icons/react";
import {
  CandlestickSeries, ColorType, CrosshairMode, HistogramSeries, LineStyle, createChart, type IChartApi, type UTCTimestamp,
} from "lightweight-charts";
import { gql } from "../api/client";

type Bar = { time: number; open: number; high: number; low: number; close: number; volume: number };
export type ChartLevels = { side?: string; entry?: number | null; stop?: number | null; target?: number | null; trigger?: number | null };

const INTERVALS = [
  { key: "5m", label: "5 min (today)" },
  { key: "1h", label: "1 hour" },
  { key: "1d", label: "Daily" },
];

/**
 * Candlestick chart for one stock with its trade levels drawn across it. Prices are cash prices; a futures trade's
 * levels sit about one basis (the futures premium) above them.
 */
export default function StockChartDialog({ symbol, levels, onClose }: { symbol: string | null; levels?: ChartLevels; onClose: () => void }) {
  const theme = useTheme();
  const box = useRef<HTMLDivElement | null>(null);
  const chartRef = useRef<IChartApi | null>(null);
  const [interval, setInterval] = useState("1h");
  const [bars, setBars] = useState<Bar[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!symbol) return;
    let alive = true;
    setBars(null);
    setError(null);
    gql<{ stockChart: Bar[] }>(
      "query ($s: String!, $i: String!) { stockChart(symbol: $s, interval: $i) { time open high low close volume } }",
      { s: symbol, i: interval },
    ).then((r) => alive && setBars(r.stockChart)).catch((e) => alive && setError(e instanceof Error ? e.message : String(e)));
    return () => { alive = false; };
  }, [symbol, interval]);

  useEffect(() => {
    const el = box.current;
    if (!el || !bars || bars.length === 0) return;
    const p = theme.palette;
    const up = p.success.main, down = p.error.main;
    const chart = createChart(el, {
      autoSize: true,
      layout: { background: { type: ColorType.Solid, color: p.background.paper }, textColor: p.text.secondary, fontFamily: theme.typography.fontFamily as string },
      grid: { vertLines: { color: alpha(p.divider, 0.6) }, horzLines: { color: alpha(p.divider, 0.6) } },
      rightPriceScale: { borderColor: p.divider },
      timeScale: { borderColor: p.divider, timeVisible: interval !== "1d", secondsVisible: false },
      crosshair: { mode: CrosshairMode.Normal },
    });
    chartRef.current = chart;
    const candles = chart.addSeries(CandlestickSeries, {
      upColor: up, downColor: down, borderUpColor: up, borderDownColor: down, wickUpColor: up, wickDownColor: down,
    });
    candles.setData(bars.map((b) => ({ time: b.time as UTCTimestamp, open: b.open, high: b.high, low: b.low, close: b.close })));
    const vol = chart.addSeries(HistogramSeries, { priceFormat: { type: "volume" }, priceScaleId: "vol" });
    chart.priceScale("vol").applyOptions({ scaleMargins: { top: 0.82, bottom: 0 } });
    vol.setData(bars.map((b) => ({ time: b.time as UTCTimestamp, value: b.volume, color: alpha(b.close >= b.open ? up : down, 0.35) })));
    const line = (price: number | null | undefined, title: string, color: string, style: LineStyle) => {
      if (price != null && price > 0) candles.createPriceLine({ price, color, lineWidth: 2, lineStyle: style, axisLabelVisible: true, title });
    };
    line(levels?.trigger, "Trigger", p.warning.main, LineStyle.Dotted);
    line(levels?.entry, "Entry", p.primary.main, LineStyle.Solid);
    line(levels?.stop, "Stop", down, LineStyle.Dashed);
    line(levels?.target, "Target", up, LineStyle.Dashed);
    chart.timeScale().fitContent();
    return () => { chart.remove(); chartRef.current = null; };
  }, [bars, theme, interval, levels]);

  const last = bars && bars.length ? bars[bars.length - 1] : null;
  const first = bars && bars.length ? bars[0] : null;
  const change = last && first ? (last.close / first.open - 1) * 100 : null;

  return (
    <Dialog open={!!symbol} onClose={onClose} maxWidth="lg" fullWidth>
      <DialogTitle sx={{ pr: 6 }}>
        <Stack direction={{ xs: "column", sm: "row" }} spacing={2} alignItems={{ sm: "center" }} justifyContent="space-between">
          <Stack direction="row" spacing={1.5} alignItems="baseline">
            <Typography variant="h6">{symbol}</Typography>
            {last && <Typography variant="h6" fontWeight={700}>{last.close.toLocaleString("en-IN", { minimumFractionDigits: 2 })}</Typography>}
            {change != null && (
              <Typography variant="body2" sx={{ color: change >= 0 ? "success.main" : "error.main" }}>
                {change >= 0 ? "▲ +" : "▼ −"}{Math.abs(change).toFixed(2)}% over view
              </Typography>
            )}
          </Stack>
          <ToggleButtonGroup size="small" exclusive value={interval} onChange={(_, v) => v && setInterval(v)}>
            {INTERVALS.map((i) => <ToggleButton key={i.key} value={i.key}>{i.label}</ToggleButton>)}
          </ToggleButtonGroup>
        </Stack>
        <IconButton aria-label="Close chart" onClick={onClose} sx={{ position: "absolute", right: 12, top: 12 }}><X size={18} /></IconButton>
      </DialogTitle>
      <DialogContent>
        {error && <Alert severity="error">{error}</Alert>}
        {bars && bars.length === 0 && (
          <Alert severity="info">
            No {interval === "5m" ? "recorded data today" : "candles"} for {symbol}. {interval === "5m" ? "The 5-minute view fills in while the recorder runs in market hours." : ""}
          </Alert>
        )}
        <Box ref={box} sx={{ height: 460, display: bars && bars.length ? "block" : "none" }} />
        {!bars && !error && <Box sx={{ height: 460, display: "grid", placeItems: "center" }}><Typography color="text.secondary">Loading…</Typography></Box>}
        <Typography variant="caption" color="text.secondary" component="p" sx={{ mt: 1 }}>
          Cash prices, IST. Lines: entry, stop, target{levels?.trigger ? ", trigger" : ""} for this trade; a futures trade's levels sit about the
          futures premium above these. 5 min is built from the recorder's one-minute readings, so wicks between readings can be missing.
        </Typography>
      </DialogContent>
    </Dialog>
  );
}
