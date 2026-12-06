-- Gamma-watch for several indices (NIFTY, BANKNIFTY, SENSEX): every row names its index, and each index's expiry
-- calendar is kept so the page can show when it next runs.

ALTER TABLE gamma_chain  ADD COLUMN IF NOT EXISTS index_name text NOT NULL DEFAULT 'NIFTY';
ALTER TABLE gamma_evals  ADD COLUMN IF NOT EXISTS index_name text NOT NULL DEFAULT 'NIFTY';
ALTER TABLE gamma_alerts ADD COLUMN IF NOT EXISTS index_name text NOT NULL DEFAULT 'NIFTY';

ALTER TABLE gamma_chain DROP CONSTRAINT IF EXISTS gamma_chain_pkey;
ALTER TABLE gamma_chain ADD PRIMARY KEY (index_name, snap_time, strike);
ALTER TABLE gamma_evals DROP CONSTRAINT IF EXISTS gamma_evals_pkey;
ALTER TABLE gamma_evals ADD PRIMARY KEY (index_name, snap_time);

-- The chain was recorded only for alerts; for building strategies the whole session is kept, with the index level
-- and each option's volume.
ALTER TABLE gamma_chain ADD COLUMN IF NOT EXISTS call_volume bigint;
ALTER TABLE gamma_chain ADD COLUMN IF NOT EXISTS put_volume bigint;

CREATE TABLE IF NOT EXISTS gamma_expiries (
    index_name text NOT NULL,
    expiry     date NOT NULL,
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (index_name, expiry)
);
