// Public gateway for friends: serves the share build of the frontend (Claude Test + Crypto only) behind one
// email/password, and forwards only whitelisted read queries to the local API. Nothing else on the laptop is exposed.
//   node share/server.mjs            (port 5090; credentials in share/share.local.json)
//   node share/server.mjs --set-login you@example.com secret   (writes the hashed credentials)
import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import crypto from "node:crypto";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const configPath = path.join(here, "share.local.json");
const dist = path.join(here, "..", "frontend", "dist-share");
const PORT = Number(process.env.SHARE_PORT ?? 5090);
const API = process.env.SHARE_API ?? "http://localhost:5080/graphql";
const SESSION_DAYS = 30;

// Root query fields friends may run. Everything else (mutations, NSE manual scan, introspection) is refused.
const ALLOWED = new Set(["strategyWallets", "cryptoWallets", "cryptoChart", "stockChart", "cryptoScan", "gammaWatch", "__typename"]);

if (process.argv[2] === "--set-login") {
  const [, , , email, password] = process.argv;
  if (!email || !password) { console.error("usage: --set-login <email> <password>"); process.exit(1); }
  const salt = crypto.randomBytes(16).toString("hex");
  const hash = crypto.scryptSync(password, salt, 64).toString("hex");
  const old = fs.existsSync(configPath) ? JSON.parse(fs.readFileSync(configPath, "utf8")) : {};
  fs.writeFileSync(configPath, JSON.stringify({
    email: email.trim().toLowerCase(), salt, hash,
    secret: old.secret ?? crypto.randomBytes(32).toString("hex"),
  }, null, 2));
  console.log("Login saved for", email);
  process.exit(0);
}

if (!fs.existsSync(configPath)) { console.error("No share/share.local.json; run with --set-login first."); process.exit(1); }
const config = JSON.parse(fs.readFileSync(configPath, "utf8"));

const sign = (v) => crypto.createHmac("sha256", config.secret).update(v).digest("hex");
const makeToken = () => { const exp = String(Date.now() + SESSION_DAYS * 864e5); return `${exp}.${sign(exp)}`; };
function validToken(t) {
  if (!t) return false;
  const [exp, sig] = t.split(".");
  if (!exp || !sig || Number(exp) < Date.now()) return false;
  const want = Buffer.from(sign(exp)), got = Buffer.from(sig);
  return want.length === got.length && crypto.timingSafeEqual(want, got);
}
const cookie = (req, name) => (req.headers.cookie ?? "").split(";").map((c) => c.trim().split("="))
  .find(([k]) => k === name)?.[1];
const authed = (req) => validToken(cookie(req, "syn_share"));

function checkLogin(email, password) {
  const hash = crypto.scryptSync(String(password ?? ""), config.salt, 64);
  const ok = crypto.timingSafeEqual(hash, Buffer.from(config.hash, "hex"));
  return ok && String(email ?? "").trim().toLowerCase() === config.email;
}

// Simple brute-force brake: 10 failed logins per IP per 15 minutes.
const fails = new Map();
const ipOf = (req) => req.headers["cf-connecting-ip"] ?? req.socket.remoteAddress ?? "?";
function blocked(ip) {
  const f = fails.get(ip);
  if (!f || Date.now() - f.since > 15 * 6e4) { fails.delete(ip); return false; }
  return f.count >= 10;
}

/** Top-level field names of the (single) operation; null when the document is not a plain query. */
function rootFields(q) {
  const src = q.replace(/#[^\n]*/g, "").replace(/"(?:[^"\\]|\\.)*"/g, '""');
  if (/\b(mutation|subscription|fragment)\b/.test(src)) return null;
  const start = src.indexOf("{");
  if (start < 0) return null;
  const head = src.slice(0, start).trim();
  if (head && !/^query\b/.test(head)) return null;
  const fields = [];
  let depth = 0, paren = 0, i = start, expectField = false, ops = 0;
  for (; i < src.length; i++) {
    const c = src[i];
    if (c === "(") { paren++; continue; }
    if (c === ")") { paren--; continue; }
    if (paren > 0) continue;
    if (c === "{") { depth++; if (depth === 1) { ops++; expectField = true; } continue; }
    if (c === "}") { depth--; if (depth === 1) expectField = true; continue; }
    if (depth !== 1) continue;
    const m = /^[_A-Za-z][_0-9A-Za-z]*/.exec(src.slice(i));
    if (!m) { if (c === "." ) return null; continue; } // fragment spreads not allowed
    i += m[0].length - 1;
    const rest = src.slice(i + 1).trimStart();
    if (rest.startsWith(":")) { continue; } // alias; the real field name follows
    if (expectField) { fields.push(m[0]); expectField = false; }
    if (!rest.startsWith("(") && !rest.startsWith("{")) expectField = true;
  }
  return ops === 1 && depth === 0 ? fields : null;
}

const types = { ".html": "text/html; charset=utf-8", ".js": "text/javascript", ".css": "text/css", ".svg": "image/svg+xml",
  ".png": "image/png", ".ico": "image/x-icon", ".woff2": "font/woff2", ".woff": "font/woff", ".json": "application/json" };

function send(res, status, body, headers = {}) {
  res.writeHead(status, { "Content-Type": "application/json", ...headers });
  res.end(typeof body === "string" ? body : JSON.stringify(body));
}
const readBody = (req) => new Promise((ok, fail) => {
  let size = 0; const parts = [];
  req.on("data", (d) => { size += d.length; if (size > 64 * 1024) { fail(new Error("too large")); req.destroy(); } else parts.push(d); });
  req.on("end", () => ok(Buffer.concat(parts).toString("utf8")));
  req.on("error", fail);
});

const server = http.createServer(async (req, res) => {
  try {
    const url = new URL(req.url, "http://x");
    const secure = req.headers["x-forwarded-proto"] === "https" || !!req.headers["cf-ray"];
    if (url.pathname === "/share/login" && req.method === "POST") {
      const ip = ipOf(req);
      if (blocked(ip)) return send(res, 429, { error: "Too many attempts; try again in 15 minutes." });
      const { email, password } = JSON.parse(await readBody(req) || "{}");
      if (!checkLogin(email, password)) {
        const f = fails.get(ip) ?? { count: 0, since: Date.now() };
        f.count++; fails.set(ip, f);
        return send(res, 401, { error: "Wrong email or password." });
      }
      fails.delete(ip);
      return send(res, 200, { ok: true }, {
        "Set-Cookie": `syn_share=${makeToken()}; HttpOnly; Path=/; SameSite=Lax; Max-Age=${SESSION_DAYS * 86400}${secure ? "; Secure" : ""}`,
      });
    }
    if (url.pathname === "/share/logout") {
      return send(res, 200, { ok: true }, { "Set-Cookie": "syn_share=; HttpOnly; Path=/; Max-Age=0" });
    }
    if (url.pathname === "/share/me") return send(res, 200, { authed: authed(req) });

    if (url.pathname === "/graphql") {
      if (!authed(req)) return send(res, 401, { errors: [{ message: "Please log in." }] });
      if (req.method !== "POST") return send(res, 405, { errors: [{ message: "POST only." }] });
      const body = JSON.parse(await readBody(req));
      const fields = typeof body.query === "string" ? rootFields(body.query) : null;
      const bad = !fields || fields.length === 0 ? ["(not a plain query)"] : fields.filter((f) => !ALLOWED.has(f));
      if (bad.length) return send(res, 403, { errors: [{ message: `Not available in the shared view: ${bad.join(", ")}` }] });
      const r = await fetch(API, {
        method: "POST",
        headers: { "Content-Type": "application/json", "X-User-Id": "11111111-1111-1111-1111-111111111111" },
        body: JSON.stringify({ query: body.query, variables: body.variables ?? {} }),
        signal: AbortSignal.timeout(60_000),
      });
      return send(res, r.status, await r.text());
    }

    // Static files of the share build; unknown paths fall back to index.html (client-side routes).
    if (req.method !== "GET" && req.method !== "HEAD") return send(res, 405, { error: "Method not allowed" });
    let file = path.normalize(path.join(dist, decodeURIComponent(url.pathname)));
    if (!file.startsWith(dist) || !fs.existsSync(file) || fs.statSync(file).isDirectory()) file = path.join(dist, "index.html");
    const ext = path.extname(file);
    res.writeHead(200, {
      "Content-Type": types[ext] ?? "application/octet-stream",
      "Cache-Control": ext === ".html" ? "no-cache" : "public, max-age=31536000, immutable",
      "X-Content-Type-Options": "nosniff",
    });
    fs.createReadStream(file).pipe(res);
  } catch (e) {
    send(res, 500, { errors: [{ message: "Gateway error" }] });
    console.error(new Date().toISOString(), e.message);
  }
});

server.listen(PORT, "127.0.0.1", () => console.log(`Share gateway on http://127.0.0.1:${PORT}`));
