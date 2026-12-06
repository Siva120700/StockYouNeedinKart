import { useEffect, useState } from "react";
import { Alert, Box, Chip, Paper, Stack, Tab, Tabs, Typography } from "@mui/material";
import { Lightning, Pulse, Target, TrendDown, TrendUp } from "@phosphor-icons/react";
import { gql } from "../api/client";
import PageFrame from "../zen_components/layout/PageFrame";
import { useZenPrimaryLayoutContext } from "../zen_components/layout/ZenPrimaryLayoutProvider";
import { Grid, Tile, when } from "./StrategyWalletsPage";

type Latest = {
  time: string; expiry: string; spot: number; callWall: number | null; putWall: number | null; pcr: number | null;
  upScore: number; downScore: number; upChecks: string; downChecks: string;
};
type GammaAlert = {
  id: number; alertTime: string; direction: string; wallStrike: number; score: number; checks: string; spot: number;
  optionStrike: number; optionType: string; optionLtp: number | null; bestMovePct: number | null; optionMaxLtp: number | null;
  optionMultiple: number | null; done: boolean;
};
type View = { indexName: string; nextExpiry: string | null; expiryToday: boolean; daysRecorded: number; latest: Latest | null; alerts: GammaAlert[] };

const INDICES = [
  { key: "NIFTY", label: "Nifty", note: "weekly, Tuesday" },
  { key: "BANKNIFTY", label: "Bank Nifty", note: "monthly" },
  { key: "SENSEX", label: "Sensex", note: "weekly, Thursday" },
];

const QUERY = `query ($i: String!) { gammaWatch(index: $i) { indexName nextExpiry expiryToday daysRecorded
  latest { time expiry spot callWall putWall pcr upScore downScore upChecks downChecks }
  alerts { id alertTime direction wallStrike score checks spot optionStrike optionType optionLtp bestMovePct optionMaxLtp optionMultiple done } } }`;

const SIGNS = [
  ["Near the wall", "Index within 0.3% of the strike with the most open interest (calls above for up, puts below for down)."],
  ["Writers covering", "Open interest at that wall is 10% or more below its high for the day."],
  ["Premium rising", "The first out-of-the-money option is up 30% or more in 15 minutes, while time decay should be shrinking it."],
  ["Straddle rising", "After 13:30, the at-the-money call + put is 5% dearer than 15 minutes ago."],
  ["Momentum", "The index has moved 0.25% or more that way in 15 minutes."],
];

const fmt = (n: number | null | undefined, d = 2) => (n == null ? "—" : n.toLocaleString("en-IN", { minimumFractionDigits: d, maximumFractionDigits: d }));

function Score({ n, dir }: { n: number; dir: "up" | "down" }) {
  const hot = n >= 3;
  return (
    <Stack direction="row" spacing={1} alignItems="baseline">
      <Typography variant="h5" sx={{ color: hot ? (dir === "up" ? "success.main" : "error.main") : "text.primary" }}>{n}/5</Typography>
      {hot && <Chip size="small" color={dir === "up" ? "success" : "error"} label="setup" />}
    </Stack>
  );
}

/** Nifty expiry-day gamma-watch: live score and the alerts with what followed each. Read-only, no trades. */
export default function GammaWatchPage() {
  const { setTitle, setBreadcrumbs, setPageActions } = useZenPrimaryLayoutContext();
  const [view, setView] = useState<View | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [index, setIndex] = useState("NIFTY");

  useEffect(() => {
    setTitle("Claude Test · Gamma watch");
    setBreadcrumbs([]);
    setPageActions([]);
    setView(null);
    let alive = true;
    const load = () => gql<{ gammaWatch: View }>(QUERY, { i: index })
      .then((r) => { if (alive) { setView(r.gammaWatch); setError(null); } })
      .catch((e) => alive && setError(e instanceof Error ? e.message : String(e)));
    void load();
    const t = window.setInterval(load, 30_000);
    return () => { alive = false; window.clearInterval(t); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [index]);

  const l = view?.latest;
  const fresh = l && Date.now() - new Date(l.time).getTime() < 5 * 60_000;
  const done = view?.alerts.filter((a) => a.done) ?? [];
  const hits = done.filter((a) => (a.optionMultiple ?? 0) >= 2).length;

  return (
    <PageFrame scroll>
      <Stack spacing={2} sx={{ p: { xs: 1.5, sm: 2.5 } }}>
        <Paper elevation={1} sx={{ p: 2.5, borderLeft: 4, borderLeftColor: "primary.main" }}>
          <Stack direction="row" spacing={1.25} alignItems="center" flexWrap="wrap" useFlexGap>
            <Typography variant="h5">Gamma watch · {INDICES.find((x) => x.key === index)?.label}</Typography>
            <Chip size="small" variant="outlined" label={fresh ? "Watching" : view?.expiryToday ? "Expiry today, waiting for 12:00" : "Idle"} />
            <Chip size="small" variant="outlined" label="Alerts only, no trades" />
          </Stack>
          <Tabs value={index} onChange={(_, v) => setIndex(v)} sx={{ mt: 1 }} variant="scrollable">
            {INDICES.map((x) => <Tab key={x.key} value={x.key} label={`${x.label} (${x.note})`} />)}
          </Tabs>
          <Typography variant="body2" color="text.secondary" sx={{ mt: 1 }}>
            Runs on this index's expiry days only. The option chain is recorded every minute for the whole session (data
            for building expiry-day strategies), and alerts run from 12:00 to 15:25. Next expiry: <b>{view?.nextExpiry ?? "—"}</b>
            {" "}· expiry days recorded so far: <b>{view?.daysRecorded ?? 0}</b>. An alert needs 3 of the 5 signs. Each alert then records the best Nifty move and the best price of its
            out-of-the-money option over the next 30 minutes, so the score can be judged before anyone trades on it.
          </Typography>
        </Paper>

        {error && <Alert severity="error">{error}</Alert>}

        {l ? (
          <Stack direction="row" spacing={1.5} flexWrap="wrap" useFlexGap>
            <Tile label={INDICES.find((x) => x.key === index)?.label ?? index} icon={<Pulse size={16} />} hint={<Typography variant="caption" color="text.secondary">{when(l.time)}</Typography>}>
              <Typography variant="h5">{fmt(l.spot)}</Typography>
            </Tile>
            <Tile label="Walls" icon={<Target size={16} />} hint={<Typography variant="caption" color="text.secondary">PCR {fmt(l.pcr, 2)}</Typography>}>
              <Typography variant="body1"><b>{fmt(l.callWall, 0)}</b> calls · <b>{fmt(l.putWall, 0)}</b> puts</Typography>
            </Tile>
            <Tile label="Up blast" icon={<TrendUp size={16} />} hint={<Typography variant="caption" color="text.secondary">{l.upChecks}</Typography>}>
              <Score n={l.upScore} dir="up" />
            </Tile>
            <Tile label="Down blast" icon={<TrendDown size={16} />} hint={<Typography variant="caption" color="text.secondary">{l.downChecks}</Typography>}>
              <Score n={l.downScore} dir="down" />
            </Tile>
          </Stack>
        ) : (
          <Alert severity="info">No reading yet. Recording starts at 09:15 on the next expiry day ({view?.nextExpiry ?? "—"}).</Alert>
        )}

        <Paper elevation={1} sx={{ p: 2 }}>
          <Stack direction="row" spacing={1} alignItems="center" sx={{ mb: 1.5 }}>
            <Lightning size={18} />
            <Typography variant="subtitle1" fontWeight={600}>Alerts</Typography>
            {done.length > 0 && <Typography variant="body2" color="text.secondary">· {hits} of {done.length} saw the option at least double</Typography>}
          </Stack>
          <Grid
            empty="No alerts yet."
            head={["Time", "Way", "Score", "Nifty", "Wall", "Option", "Price then", "Best in 30 min", "Best index move", "Signs"]}
            rows={(view?.alerts ?? []).map((a) => [
              when(a.alertTime),
              <Chip key="d" size="small" variant="outlined" color={a.direction === "up" ? "success" : "error"} label={a.direction === "up" ? "UP" : "DOWN"} />,
              `${a.score}/5`,
              fmt(a.spot),
              fmt(a.wallStrike, 0),
              `${fmt(a.optionStrike, 0)} ${a.optionType}`,
              fmt(a.optionLtp),
              <Box key="m" component="span" sx={{ fontWeight: 600, color: (a.optionMultiple ?? 0) >= 2 ? "success.main" : "text.primary" }}>
                {fmt(a.optionMaxLtp)}{a.optionMultiple != null ? ` (×${fmt(a.optionMultiple)})` : ""}{a.done ? "" : " · following"}
              </Box>,
              a.bestMovePct == null ? "—" : `${a.bestMovePct >= 0 ? "+" : ""}${a.bestMovePct.toFixed(2)}%`,
              <Typography key="c" variant="caption" color="text.secondary">{a.checks}</Typography>,
            ])}
          />
        </Paper>

        <Paper elevation={1} sx={{ p: 2 }}>
          <Typography variant="subtitle1" fontWeight={600} sx={{ mb: 1 }}>The five signs</Typography>
          <Stack spacing={0.75}>
            {SIGNS.map(([name, text]) => (
              <Typography key={name} variant="body2"><b>{name}.</b> <Box component="span" color="text.secondary">{text}</Box></Typography>
            ))}
          </Stack>
          <Typography variant="caption" color="text.secondary" component="p" sx={{ mt: 1.5 }}>
            Most expiry days end pinned near the wall with no blast. These thresholds are plain starting values, not fitted
            to past data; trust them only after the alert record shows they work. Buying out-of-the-money options on
            expiry day can lose the whole premium in minutes.
          </Typography>
        </Paper>
      </Stack>
    </PageFrame>
  );
}
