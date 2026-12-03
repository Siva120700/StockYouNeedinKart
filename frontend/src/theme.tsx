import { createContext, useContext, useMemo, useState, type ReactNode } from "react";
import { CssBaseline, ThemeProvider, alpha, createTheme, type PaletteMode } from "@mui/material";

/** Light keeps the app's green brand; dark is a trading-terminal look. Chosen with the header toggle, kept per browser. */
const STORAGE_KEY = "syn-theme-mode";

const tokens = {
  light: {
    primary: "#1b5e40",
    secondary: "#d4a017",
    success: "#1b7f4b",
    error: "#c62828",
    warning: "#b26a00",
    bg: "#f4f6f5",
    paper: "#ffffff",
    head: "#f0f3f1",
    text: "#14211b",
    muted: "#5b6b63",
    divider: "#e3e8e5",
  },
  dark: {
    primary: "#22c55e",
    secondary: "#facc15",
    success: "#22c55e",
    error: "#f87171",
    warning: "#fbbf24",
    bg: "#0b0f14",
    paper: "#131a22",
    head: "#18212b",
    text: "#e6edf3",
    muted: "#8b98a5",
    divider: "#26313c",
  },
} as const;

export function buildTheme(mode: PaletteMode) {
  const t = tokens[mode];
  return createTheme({
    palette: {
      mode,
      primary: { main: t.primary },
      secondary: { main: t.secondary },
      success: { main: t.success },
      error: { main: t.error },
      warning: { main: t.warning },
      background: { default: t.bg, paper: t.paper },
      text: { primary: t.text, secondary: t.muted },
      divider: t.divider,
    },
    typography: {
      fontFamily: '"DM Sans", "Segoe UI", system-ui, sans-serif',
      h5: { fontWeight: 700, letterSpacing: "-0.01em" },
      h6: { fontWeight: 650, letterSpacing: "-0.005em" },
      subtitle2: { fontWeight: 600 },
      button: { textTransform: "none", fontWeight: 600 },
    },
    shape: { borderRadius: 10 },
    components: {
      MuiCssBaseline: {
        styleOverrides: {
          // Digits line up in tables and tiles in both modes.
          body: { fontVariantNumeric: "tabular-nums" },
          "*::-webkit-scrollbar": { width: 10, height: 10 },
          "*::-webkit-scrollbar-thumb": { background: t.divider, borderRadius: 8 },
        },
      },
      MuiPaper: {
        styleOverrides: {
          root: { backgroundImage: "none" },
          outlined: { borderColor: t.divider },
          elevation1: {
            boxShadow: mode === "light" ? "0 1px 2px rgba(16,24,20,0.06), 0 1px 3px rgba(16,24,20,0.08)" : "none",
            border: mode === "dark" ? `1px solid ${t.divider}` : undefined,
          },
        },
      },
      MuiCard: {
        styleOverrides: {
          root: {
            borderColor: t.divider,
            boxShadow: mode === "light" ? "0 1px 2px rgba(16,24,20,0.05)" : "none",
          },
        },
      },
      MuiAppBar: { styleOverrides: { root: { backgroundImage: "none", borderBottom: `1px solid ${t.divider}` } } },
      MuiTableCell: {
        styleOverrides: {
          root: { borderBottomColor: t.divider },
          head: {
            backgroundColor: t.head,
            color: t.muted,
            fontWeight: 600,
            fontSize: "0.75rem",
            textTransform: "uppercase",
            letterSpacing: "0.04em",
          },
        },
      },
      MuiTableRow: {
        styleOverrides: { hover: { "&:hover": { backgroundColor: `${alpha(t.primary, mode === "dark" ? 0.08 : 0.04)} !important` } } },
      },
      MuiChip: { styleOverrides: { root: { fontWeight: 600 } } },
      MuiButton: { defaultProps: { disableElevation: true } },
      MuiAlert: { styleOverrides: { root: { borderRadius: 10 } } },
      MuiListItemButton: {
        styleOverrides: {
          root: {
            "&.active": {
              backgroundColor: alpha(t.primary, mode === "dark" ? 0.16 : 0.1),
              color: t.primary,
              "& .MuiListItemIcon-root": { color: t.primary },
            },
          },
        },
      },
    },
  });
}

type ModeContext = { mode: PaletteMode; toggle: () => void };
const Ctx = createContext<ModeContext>({ mode: "light", toggle: () => {} });
export const useThemeMode = () => useContext(Ctx);

export function AppThemeProvider({ children }: { children: ReactNode }) {
  const [mode, setMode] = useState<PaletteMode>(() => {
    // ?theme=dark or ?theme=light in the address picks a theme for that link.
    const asked = new URLSearchParams(window.location.search).get("theme");
    if (asked === "dark" || asked === "light") return asked;
    return (localStorage.getItem(STORAGE_KEY) as PaletteMode | null) === "dark" ? "dark" : "light";
  });
  const theme = useMemo(() => buildTheme(mode), [mode]);
  const value = useMemo(() => ({
    mode,
    toggle: () => setMode((m) => {
      const next = m === "dark" ? "light" : "dark";
      localStorage.setItem(STORAGE_KEY, next);
      return next;
    }),
  }), [mode]);
  return (
    <Ctx.Provider value={value}>
      <ThemeProvider theme={theme}>
        <CssBaseline />
        {children}
      </ThemeProvider>
    </Ctx.Provider>
  );
}
