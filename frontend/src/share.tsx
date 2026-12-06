import { Alert, Box, Button, Paper, Stack, TextField, Typography } from "@mui/material";
import { useEffect, useState, type ReactNode } from "react";

/** True in the build shared with friends (Claude Test + Crypto only, behind a login). */
export const SHARE = import.meta.env.VITE_SHARE === "1";

/** Shows the login form until the gateway's session cookie is set. */
export function ShareGate({ children }: { children: ReactNode }) {
  const [state, setState] = useState<"checking" | "in" | "out">(SHARE ? "checking" : "in");
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (!SHARE) return;
    fetch("/share/me").then((r) => r.json()).then((j) => setState(j.authed ? "in" : "out")).catch(() => setState("out"));
  }, []);

  if (state === "in") return <>{children}</>;
  if (state === "checking") return null;

  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const r = await fetch("/share/login", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ email, password }),
      });
      if (r.ok) setState("in");
      else setError(((await r.json()) as { error?: string }).error ?? "Login failed.");
    } catch {
      setError("Cannot reach the server; it may be offline.");
    } finally {
      setBusy(false);
    }
  };

  return (
    <Box minHeight="100vh" display="flex" alignItems="center" justifyContent="center" bgcolor="background.default" p={2}>
      <Paper component="form" onSubmit={submit} sx={{ p: 4, width: "100%", maxWidth: 360 }}>
        <Stack spacing={2}>
          <Typography variant="h5" sx={{ fontFamily: '"Instrument Serif", Georgia, serif' }}>StockYouNeed</Typography>
          <Typography variant="body2" color="text.secondary">Paper-trading strategy wallets. Sign in to view.</Typography>
          {error && <Alert severity="error">{error}</Alert>}
          <TextField label="Email" type="email" value={email} onChange={(e) => setEmail(e.target.value)} autoComplete="username" required autoFocus />
          <TextField label="Password" type="password" value={password} onChange={(e) => setPassword(e.target.value)} autoComplete="current-password" required />
          <Button type="submit" variant="contained" disabled={busy}>{busy ? "Signing in…" : "Sign in"}</Button>
        </Stack>
      </Paper>
    </Box>
  );
}
