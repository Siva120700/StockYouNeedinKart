import {
  Box,
  Collapse,
  Divider,
  List,
  ListItemButton,
  ListItemIcon,
  ListItemText,
  Stack,
  Typography,
  IconButton,
} from "@mui/material";
import {
  ChartLine,
  ChartPieSlice,
  CaretDown,
  CaretRight,
  ArrowsClockwise,
  CurrencyBtc,
  Flask,
  Drop,
  Lightning,
  ListChecks,
  MagnifyingGlass,
  Newspaper,
  Notebook,
  Pulse,
  SidebarSimple,
  SquaresFour,
  TrendUp,
} from "@phosphor-icons/react";
import { useState } from "react";
import { NavLink, useLocation } from "react-router-dom";
import { DEFAULT_ICON_SIZE } from "../../constants";
import { SHARE } from "../../share";

const navItems = [
  { to: "/ltp", label: "Live LTP", icon: Pulse },
  { to: "/sector-scope", label: "Sector Scope", icon: SquaresFour },
  { to: "/sector-rotation", label: "Sector Intelligence", icon: ChartPieSlice },
  { to: "/analyze", label: "Analyze Stock", icon: MagnifyingGlass },
  { to: "/news", label: "News", icon: Newspaper },
  { to: "/signals", label: "Signals", icon: ChartLine },
  { to: "/liquidity", label: "Liquidity", icon: Drop },
  { to: "/liquidity-fresh", label: "Liquidity Fresh", icon: Drop },
  { to: "/liquidity-v2", label: "Liquidity V2", icon: Drop },
  { to: "/momentum-v2", label: "Momentum V2", icon: Lightning },
  { to: "/momentum-v3", label: "Momentum V3", icon: Lightning },
  { to: "/spike-15m", label: "15m Spike", icon: TrendUp },
  { to: "/confluence", label: "Confluence", icon: ChartLine },
  { to: "/breakout", label: "Breakout", icon: ChartLine },
  { to: "/trade-score", label: "Trade Score", icon: ChartLine },
  { to: "/options-intraday", label: "Options Intraday", icon: ChartLine },
  { to: "/index-options", label: "Index Options", icon: ChartLine },
  { to: "/accuracy", label: "Accuracy", icon: Notebook },
  { to: "/backtest", label: "Backtest", icon: Notebook },
  { to: "/paper", label: "Paper Trading", icon: Notebook },
  { to: "/positions", label: "Positions", icon: ListChecks },
];

/** Live paper-wallet tests of the strategies built with Claude, one page each. */
const claudeTest = [
  { to: "/claude-test/fresh-cross", label: "Fresh 2-day Cross", icon: TrendUp },
  { to: "/claude-test/smc", label: "SMC (2% stop)", icon: ChartLine },
  { to: "/claude-test/hourly-cross", label: "Cross (15-min close)", icon: Pulse },
  { to: "/claude-test/gamma-watch", label: "Gamma watch", icon: Lightning },
];

/** Crypto paper wallets (Binance perpetuals), each strategy at 2x and 5x. */
const cryptoTest = [
  { to: "/crypto/fresh-cross", label: "Fresh 2-day Cross", icon: TrendUp },
  { to: "/crypto/smc", label: "SMC", icon: ChartLine },
  { to: "/crypto/cross-15m", label: "1-hour Levels, 15-min Cross", icon: Pulse },
  { to: "/crypto/fresh-retest", label: "Fresh Cross + Retest", icon: ArrowsClockwise },
  { to: "/crypto/cross-15m-retest", label: "1-hour Levels, 15-min Retest", icon: ArrowsClockwise },
];

type LeftPanelProps = {
  isMobile: boolean;
  isDocked: boolean;
  handleMobileLeftDrawerClose: () => void;
  handleLeftDrawerDock: () => void;
};

export default function LeftPanel({
  isMobile,
  handleLeftDrawerDock,
  handleMobileLeftDrawerClose,
}: LeftPanelProps) {
  const inTest = useLocation().pathname.startsWith("/claude-test");
  const [open, setOpen] = useState(true);
  const inCrypto = useLocation().pathname.startsWith("/crypto");
  const [cryptoOpen, setCryptoOpen] = useState(true);
  const link = (item: { to: string; label: string; icon: typeof Pulse }, indent = false) => {
    const Icon = item.icon;
    return (
      <ListItemButton
        key={item.to}
        component={NavLink}
        to={item.to}
        onClick={isMobile ? handleMobileLeftDrawerClose : undefined}
        sx={{ borderRadius: 1, mb: 0.5, pl: indent ? 4 : undefined, "&.active": { bgcolor: "action.selected" } }}
      >
        <ListItemIcon sx={{ minWidth: 36 }}>
          <Icon size={DEFAULT_ICON_SIZE} />
        </ListItemIcon>
        <ListItemText primary={item.label} />
      </ListItemButton>
    );
  };
  return (
    <Stack height="100%" sx={{ bgcolor: "background.paper" }}>
      <Stack
        direction="row"
        alignItems="center"
        justifyContent="space-between"
        px={2}
        py={1.5}
      >
        <Typography
          variant="h6"
          sx={{ fontFamily: '"Instrument Serif", Georgia, serif', fontWeight: 400 }}
        >
          StockYouNeed
        </Typography>
        <IconButton size="small" onClick={handleLeftDrawerDock} title="Dock / undock">
          <SidebarSimple size={DEFAULT_ICON_SIZE} />
        </IconButton>
      </Stack>
      <Divider />
      <List sx={{ flex: 1, px: 1, overflow: "auto" }}>
        <ListItemButton onClick={() => setOpen(!open)} sx={{ borderRadius: 1, mb: 0.5, bgcolor: inTest && !open ? "action.selected" : undefined }}>
          <ListItemIcon sx={{ minWidth: 36 }}>
            <Flask size={DEFAULT_ICON_SIZE} />
          </ListItemIcon>
          <ListItemText primary="Claude Test" />
          {open ? <CaretDown size={16} /> : <CaretRight size={16} />}
        </ListItemButton>
        <Collapse in={open} timeout="auto" unmountOnExit>
          {claudeTest.map((item) => link(item, true))}
        </Collapse>
        <ListItemButton onClick={() => setCryptoOpen(!cryptoOpen)} sx={{ borderRadius: 1, mb: 0.5, bgcolor: inCrypto && !cryptoOpen ? "action.selected" : undefined }}>
          <ListItemIcon sx={{ minWidth: 36 }}>
            <CurrencyBtc size={DEFAULT_ICON_SIZE} />
          </ListItemIcon>
          <ListItemText primary="Crypto" />
          {cryptoOpen ? <CaretDown size={16} /> : <CaretRight size={16} />}
        </ListItemButton>
        <Collapse in={cryptoOpen} timeout="auto" unmountOnExit>
          {cryptoTest.map((item) => link(item, true))}
        </Collapse>
        {!SHARE && navItems.map((item) => {
          const Icon = item.icon;
          return (
            <ListItemButton
              key={item.to}
              component={NavLink}
              to={item.to}
              onClick={isMobile ? handleMobileLeftDrawerClose : undefined}
              sx={{
                borderRadius: 1,
                mb: 0.5,
                "&.active": {
                  bgcolor: "action.selected",
                },
              }}
            >
              <ListItemIcon sx={{ minWidth: 36 }}>
                <Icon size={DEFAULT_ICON_SIZE} />
              </ListItemIcon>
              <ListItemText primary={item.label} />
            </ListItemButton>
          );
        })}
      </List>
      <Box px={2} py={1.5}>
        <Typography variant="caption" color="text.secondary">
          {SHARE ? "Paper trading only · not investment advice" : "Market data via Angel · thin UI"}
        </Typography>
        {SHARE && (
          <Typography variant="caption" component="a" href="#" display="block" color="text.secondary"
            onClick={(e: React.MouseEvent) => { e.preventDefault(); fetch("/share/logout").then(() => location.reload()); }}>
            Sign out
          </Typography>
        )}
      </Box>
    </Stack>
  );
}
