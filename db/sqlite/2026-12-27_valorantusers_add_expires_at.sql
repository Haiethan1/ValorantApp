-- Not idempotent (SQLite has no ADD COLUMN IF NOT EXISTS): the app adds both columns idempotently
-- at startup; run this only against a database that has neither column.
ALTER TABLE ValorantUsers ADD COLUMN expires_at TEXT;
ALTER TABLE ValorantUsers ADD COLUMN active_since TEXT;
