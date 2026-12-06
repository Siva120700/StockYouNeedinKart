-- Gamma-watch: on Nifty expiry days, every minute from 12:00, the option chain around the money and a score of the
-- signs that often come before a gamma blast. Alerts keep what happened in the next 30 minutes, so the score can be
-- judged on its record before anyone trades on it.

CREATE TABLE IF NOT EXISTS gamma_chain (
    snap_time  timestamptz   NOT NULL,
    expiry     date          NOT NULL,
    strike     numeric(10,2) NOT NULL,
    call_oi    bigint        NOT NULL,
    put_oi     bigint        NOT NULL,
    call_ltp   numeric(12,2),
    put_ltp    numeric(12,2),
    PRIMARY KEY (snap_time, strike)
);

CREATE TABLE IF NOT EXISTS gamma_evals (
    snap_time   timestamptz   PRIMARY KEY,
    expiry      date          NOT NULL,
    spot        numeric(12,2) NOT NULL,
    call_wall   numeric(10,2),
    put_wall    numeric(10,2),
    pcr         numeric(8,3),
    up_score    int           NOT NULL,
    down_score  int           NOT NULL,
    up_checks   text          NOT NULL,
    down_checks text          NOT NULL
);

CREATE TABLE IF NOT EXISTS gamma_alerts (
    id             bigserial     PRIMARY KEY,
    alert_time     timestamptz   NOT NULL,
    expiry         date          NOT NULL,
    direction      text          NOT NULL CHECK (direction IN ('up', 'down')),
    wall_strike    numeric(10,2) NOT NULL,
    score          int           NOT NULL,
    checks         text          NOT NULL,
    spot           numeric(12,2) NOT NULL,
    option_strike  numeric(10,2) NOT NULL,
    option_type    text          NOT NULL,
    option_ltp     numeric(12,2),
    -- Filled in during the next 30 minutes.
    best_spot      numeric(12,2),
    best_move_pct  numeric(8,3),
    option_max_ltp numeric(12,2),
    option_multiple numeric(10,2),
    done           boolean       NOT NULL DEFAULT false
);

CREATE INDEX IF NOT EXISTS gamma_alerts_time ON gamma_alerts (alert_time DESC);
