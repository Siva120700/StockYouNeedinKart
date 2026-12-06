-- Crypto paper wallets: Binance USDT perpetuals, Rs 1,00,000 per strategy and leverage. No orders are placed.
CREATE TABLE IF NOT EXISTS crypto_signals (
    id            BIGSERIAL PRIMARY KEY,
    strategy      TEXT        NOT NULL,
    symbol        TEXT        NOT NULL,
    side          TEXT        NOT NULL,
    signal_time   TIMESTAMPTZ NOT NULL,
    utc_day       DATE        NOT NULL,
    level         NUMERIC     NOT NULL,
    price         NUMERIC     NOT NULL,
    stop          NUMERIC,
    target        NUMERIC,
    oi_ok         BOOLEAN,
    aggression_ok BOOLEAN,
    volume_ok     BOOLEAN,
    buy_share     NUMERIC,
    passed        BOOLEAN,
    verdict       TEXT        NOT NULL,
    UNIQUE (strategy, symbol, side, utc_day)
);
CREATE INDEX IF NOT EXISTS ix_crypto_signals_time ON crypto_signals (signal_time DESC);

CREATE TABLE IF NOT EXISTS crypto_positions (
    id          BIGSERIAL PRIMARY KEY,
    signal_id   BIGINT REFERENCES crypto_signals (id),
    strategy    TEXT        NOT NULL,
    leverage    INT         NOT NULL,
    symbol      TEXT        NOT NULL,
    side        TEXT        NOT NULL,
    entry_time  TIMESTAMPTZ NOT NULL,
    entry       NUMERIC     NOT NULL,
    stop        NUMERIC     NOT NULL,
    target      NUMERIC     NOT NULL,
    notional    NUMERIC     NOT NULL,   -- rupees of exposure
    margin      NUMERIC     NOT NULL,   -- rupees blocked = notional / leverage
    hold_until  TIMESTAMPTZ NOT NULL,
    last_price  NUMERIC,
    exit_time   TIMESTAMPTZ,
    exit        NUMERIC,
    exit_reason TEXT,
    pnl         NUMERIC
);
CREATE INDEX IF NOT EXISTS ix_crypto_positions_open ON crypto_positions (strategy, leverage) WHERE exit_time IS NULL;
