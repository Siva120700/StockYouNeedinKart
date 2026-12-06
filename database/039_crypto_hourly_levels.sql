-- The 15-minute crypto strategies now take levels from hourly candles, so one coin and side can signal several times
-- a day: one signal per level instead of one per day. Daily strategies keep one level a day, so nothing changes there.
ALTER TABLE crypto_signals DROP CONSTRAINT IF EXISTS crypto_signals_strategy_symbol_side_utc_day_key;
CREATE UNIQUE INDEX IF NOT EXISTS ux_crypto_signals_level ON crypto_signals (strategy, symbol, side, utc_day, level);
