import { useEffect, useRef, useState } from "react";
import {
  Alert, Box, Dialog, DialogContent, DialogTitle, IconButton, Stack, ToggleButton, ToggleButtonGroup, Typography, alpha, useTheme,
} from "@mui/material";
import { X } from "@phosphor-icons/react";
import {
  CandlestickSeries, ColorType, CrosshairMode, HistogramSeries, LineStyle, createChart, type IChartApi, type ISeriesApi, type UTCTimestamp,
} from "lightweight-charts";
import { gql } from "../api/client";

type Bar = { time: number; open: number; high: number; low: number; close: number; volume: number };
export type ChartLevels = { side?: string; entry?: number | null; stop?: number | null; target?: number | null; trigger?: number | null };

const CRYPTO_INTERVALS = [
  { key: "5m", label: "5 min" },
  { key: "15m", label: "15 min" },
  { key: "1h", label: "1 hour" },
  { key: "1d", label: "Daily" },
];
const INTERVALS = [
  { key: "5m", label: "5 min (today)" },
  { key: "1h", label: "1 hour" },
  { key: "1d", label: "Daily" },
];

/**
 * Candlestick chart for one stock with its trade levels drawn across it. Prices are cash prices; a futures trade's
 * levels sit about one basis (the futures premium) above them.
 */
export default function StockChartDialog({ symbol, levels, onClose, source = "stock" }: {
  symbol: string | null; levels?: ChartLevels; onClose: () => void; source?: "stock" | "crypto";
}) {
  const crypto = source === "crypto";
  const theme = useTheme();
  const box = useRef<HTMLDivElement | null>(null);
  const chartRef = useRef<IChartApi | null>(null);
  const [interval, setInterval] = useState("1h");
  const [bars, setBars] = useState<Bar[] | null>(null);
  // Refreshed candles update the drawn series in place, without rebuilding the chart (keeps zoom).
  const [live, setLive] = useState<Bar[] | null>(null);
  const seriesRef = useRef<{ c: ISeriesApi<"Candlestick">; v: ISeriesApi<"Histogram"> } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const levelsKey = JSON.stringify(levels ?? {});

  useEffect(() => {
    if (!symbol) return;
    let alive = true;
    setBars(null);
    setLive(null);
    setError(null);
    gql<{ stockChart: Bar[] }>(
      `query ($s: String!, $i: String!) { stockChart: ${crypto ? "cryptoChart" : "stockChart"}(symbol: $s, interval: $i) { time open high low close volume } }`,
      { s: symbol, i: interval },
    ).then((r) => alive && setBars(r.stockChart)).catch((e) => alive && setError(e instanceof Error ? e.message : String(e)));
    // Refresh while open so the last candle follows the live price.
    const t = window.setInterval(() => {
      gql<{ stockChart: Bar[] }>(
        `query ($s: String!, $i: String!) { stockChart: ${crypto ? "cryptoChart" : "stockChart"}(symbol: $s, interval: $i) { time open high low close volume } }`,
        { s: symbol, i: interval },
      ).then((r) => alive && setLive(r.stockChart)).catch(() => {});
    }, 10_000);
    return () => { alive = false; window.clearInterval(t); };
  }, [symbol, interval, crypto]);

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
    if (crypto) {
      // Coins run from 0.00001 to 100,000: show enough decimals for the price.
      const lastClose = bars[bars.length - 1].close;
      const precision = lastClose >= 100 ? 2 : lastClose >= 1 ? 4 : lastClose >= 0.01 ? 6 : 8;
      candles.applyOptions({ priceFormat: { type: "price", precision, minMove: 1 / 10 ** precision } });
    }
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
    seriesRef.current = { c: candles, v: vol };
    chart.timeScale().fitContent();
    return () => { chart.remove(); chartRef.current = null; seriesRef.current = null; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [bars, theme, interval, levelsKey]);

  useEffect(() => {
    const s = seriesRef.current;
    const chart = chartRef.current;
    if (!s || !chart || !live || live.length === 0) return;
    const p = theme.palette;
    // Replace the data and put the view back. update() on any bar older than the last one throws, and an error
    // thrown here blanked the whole dialog on the first refresh.
    try {
      const view = chart.timeScale().getVisibleLogicalRange();
      s.c.setData(live.map((b) => ({ time: b.time as UTCTimestamp, open: b.open, high: b.high, low: b.low, close: b.close })));
      s.v.setData(live.map((b) => ({ time: b.time as UTCTimestamp, value: b.volume, color: alpha(b.close >= b.open ? p.success.main : p.error.main, 0.35) })));
      if (view) chart.timeScale().setVisibleLogicalRange(view);
    } catch (e) {
      console.warn("chart refresh skipped", e);
    }
  }, [live, theme]);

  const shown = live && live.length ? live : bars;
  const last = shown && shown.length ? shown[shown.length - 1] : null;
  const first = shown && shown.length ? shown[0] : null;
  const change = last && first ? (last.close / first.open - 1) * 100 : null;

  return (
    <Dialog open={!!symbol} onClose={onClose} maxWidth="lg" fullWidth>
      <DialogTitle sx={{ pr: 6 }}>
        <Stack direction={{ xs: "column", sm: "row" }} spacing={2} alignItems={{ sm: "center" }} justifyContent="space-between">
          <Stack direction="row" spacing={1.5} alignItems="baseline">
            <Typography variant="h6">{symbol}</Typography>
            {last && <Typography variant="h6" fontWeight={700}>{last.close.toLocaleString("en-IN", { minimumFractionDigits: 2, maximumFractionDigits: crypto ? 8 : 2 })}</Typography>}
            {change != null && (
              <Typography variant="body2" sx={{ color: change >= 0 ? "success.main" : "error.main" }}>
                {change >= 0 ? "▲ +" : "▼ −"}{Math.abs(change).toFixed(2)}% over view
              </Typography>
            )}
          </Stack>
          <ToggleButtonGroup size="small" exclusive value={interval} onChange={(_, v) => v && setInterval(v)}>
            {(crypto ? CRYPTO_INTERVALS : INTERVALS).map((i) => <ToggleButton key={i.key} value={i.key}>{i.label}</ToggleButton>)}
          </ToggleButtonGroup>
        </Stack>
        <IconButton aria-label="Close chart" onClick={onClose} sx={{ position: "absolute", right: 12, top: 12 }}><X size={18} /></IconButton>
      </DialogTitle>
      <DialogContent>
        {error && <Alert severity="error">{error}</Alert>}
        {bars && bars.length === 0 && (
          <Alert severity="info">
            No {interval === "5m" && !crypto ? "recorded data today" : "candles"} for {symbol}. {interval === "5m" && !crypto ? "The 5-minute view fills in while the recorder runs in market hours." : ""}
          </Alert>
        )}
        <Box ref={box} sx={{ height: 460, display: bars && bars.length ? "block" : "none" }} />
        {!bars && !error && <Box sx={{ height: 460, display: "grid", placeItems: "center" }}><Typography color="text.secondary">Loading…</Typography></Box>}
        <Typography variant="caption" color="text.secondary" component="p" sx={{ mt: 1 }}>
          {crypto ? <>Binance USDT perpetual (futures) prices in USDT, times in IST. Lines: entry, stop, target for this trade.</> : <>Cash prices, IST. Lines: entry, stop, target{levels?.trigger ? ", trigger" : ""} for this trade, in equity terms (the futures trade is
          judged on these). 5 min is built from the recorder's one-minute readings, so wicks between readings can be missing.</>}
        </Typography>
      </DialogContent>
    </Dialog>
  );
}
