-- Live paper wallets (Rs 3,00,000 per strategy family), built on the order-flow paper trades. No orders are placed.
ALTER TABLE order_flow_candidates
  ADD COLUMN IF NOT EXISTS in_wallet  boolean NOT NULL DEFAULT false,
  ADD COLUMN IF NOT EXISTS lots       int,
  ADD COLUMN IF NOT EXISTS margin     numeric(14,2),
  ADD COLUMN IF NOT EXISTS last_price numeric(14,4),
  ADD COLUMN IF NOT EXISTS pnl        numeric(14,2);   -- rupees after charges, wallet trades only

-- One row per family per trading day, rewritten through the day; the last write of a day is its close.
CREATE TABLE IF NOT EXISTS strategy_wallet_days (
  family         text NOT NULL,
  trade_date     date NOT NULL,
  equity         numeric(14,2) NOT NULL,
  cash           numeric(14,2) NOT NULL,
  margin_used    numeric(14,2) NOT NULL,
  realized_today numeric(14,2) NOT NULL,
  realized       numeric(14,2) NOT NULL,
  unrealized     numeric(14,2) NOT NULL,
  open_positions int NOT NULL,
  opened         int NOT NULL,
  closed         int NOT NULL,
  updated_at     timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (family, trade_date)
);
