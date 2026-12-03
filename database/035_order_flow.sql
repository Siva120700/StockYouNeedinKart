-- Append-only order-flow history. Shared market data: no user rows, no orders.
CREATE TABLE IF NOT EXISTS order_flow_snapshots (
  instrument_id uuid NOT NULL REFERENCES instruments (id) ON DELETE CASCADE,
  snap_time     timestamptz NOT NULL,
  symbol_token  text NOT NULL,
  expiry        date NOT NULL,
  spot          numeric(14,4),
  ltp           numeric(14,4) NOT NULL,
  volume        bigint NOT NULL, -- cumulative for the session
  oi            bigint NOT NULL,
  bid           numeric(14,4),
  ask           numeric(14,4),
  tot_buy_qty   bigint,
  tot_sell_qty  bigint,
  depth         jsonb,           -- best 5 bids and asks
  PRIMARY KEY (instrument_id, snap_time, symbol_token)
);
CREATE INDEX IF NOT EXISTS order_flow_snapshots_time_idx ON order_flow_snapshots (snap_time);

CREATE TABLE IF NOT EXISTS option_oi_snapshots (
  symbol_token  text NOT NULL,
  snap_time     timestamptz NOT NULL,
  instrument_id uuid NOT NULL REFERENCES instruments (id) ON DELETE CASCADE,
  expiry        date NOT NULL,
  option_type   text NOT NULL,
  strike        numeric(18,4) NOT NULL,
  ltp           numeric(14,4),
  volume        bigint,
  oi            bigint,
  bid           numeric(14,4),
  ask           numeric(14,4),
  PRIMARY KEY (symbol_token, snap_time)
);
CREATE INDEX IF NOT EXISTS option_oi_snapshots_inst_idx ON option_oi_snapshots (instrument_id, snap_time);

-- Every triggered setup (fresh 2-day cross or SMC), passed or rejected, with its paper outcome.
CREATE TABLE IF NOT EXISTS order_flow_candidates (
  id            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  strategy      text NOT NULL, -- 'fresh_cross' or 'smc_*'
  rules_version int NOT NULL,
  trade_date    date NOT NULL,
  instrument_id uuid NOT NULL REFERENCES instruments (id) ON DELETE CASCADE,
  symbol        text NOT NULL,
  side          text NOT NULL CHECK (side IN ('buy', 'sell')),
  sector        text NOT NULL,
  sector_score  int NOT NULL,
  symbol_token  text NOT NULL,
  expiry        date NOT NULL,
  lot_size      int NOT NULL,
  entry_time    timestamptz NOT NULL,
  entry         numeric(14,4) NOT NULL,
  basis         numeric(14,4) NOT NULL,
  initial_stop  numeric(14,4) NOT NULL,
  stop          numeric(14,4) NOT NULL,
  target        numeric(14,4) NOT NULL,
  oi_ok         boolean,
  aggression_ok boolean,
  volume_ok     boolean,
  sector_ok     boolean,
  passed        boolean,         -- NULL = not enough data to judge
  exit_time     timestamptz,
  exit          numeric(14,4),
  exit_reason   text,
  net_pct       numeric(10,4),
  UNIQUE (trade_date, instrument_id, side, strategy)
);

CREATE OR REPLACE VIEW order_flow_results AS
SELECT strategy, rules_version, side,
       CASE WHEN passed IS NULL THEN 'not judged' WHEN passed THEN 'passed' ELSE 'rejected' END AS grp,
       count(*) AS trades, count(DISTINCT trade_date) AS days,
       round(100.0 * avg((net_pct > 0)::int), 1) AS win_pct,
       round(avg(net_pct), 3) AS avg_net_pct, round(min(net_pct), 2) AS worst_pct
FROM order_flow_candidates WHERE net_pct IS NOT NULL
GROUP BY 1, 2, 3, 4;
