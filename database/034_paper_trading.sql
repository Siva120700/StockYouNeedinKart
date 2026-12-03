-- Paper wallet + untrimmed history used by portfolio backtests (market_bars is trimmed by the Worker).
CREATE TABLE IF NOT EXISTS paper_bars (
  instrument_id uuid NOT NULL REFERENCES instruments (id) ON DELETE CASCADE,
  interval      text NOT NULL CHECK (interval IN ('1d', '1h')),
  bar_time      timestamptz NOT NULL,
  open numeric(14,4) NOT NULL, high numeric(14,4) NOT NULL,
  low  numeric(14,4) NOT NULL, close numeric(14,4) NOT NULL,
  volume bigint NOT NULL,
  PRIMARY KEY (instrument_id, interval, bar_time)
);
CREATE TABLE IF NOT EXISTS paper_wallets (
  user_id    uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
  strategy   text NOT NULL,
  start_date date NOT NULL,
  state      jsonb NOT NULL,
  updated_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (user_id, strategy)
);
CREATE TABLE IF NOT EXISTS paper_backtests (
  id         uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  user_id    uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
  strategy   text NOT NULL,
  from_date  date NOT NULL,
  to_date    date NOT NULL,
  result     jsonb NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS paper_backtests_user_idx ON paper_backtests (user_id, created_at DESC);
