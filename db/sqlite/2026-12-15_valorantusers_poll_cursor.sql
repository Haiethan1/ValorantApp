-- Not idempotent (SQLite has no ADD COLUMN IF NOT EXISTS): run once BEFORE deploying the new build,
-- or skip this script because the app upgrades the table idempotently on startup (ITable.CreateTables).
ALTER TABLE ValorantUsers ADD COLUMN next_poll_at TEXT;
ALTER TABLE ValorantUsers ADD COLUMN last_polled_at TEXT;
ALTER TABLE ValorantUsers ADD COLUMN is_active INTEGER NOT NULL DEFAULT 1;
ALTER TABLE ValorantUsers ADD COLUMN is_main INTEGER NOT NULL DEFAULT 1;
