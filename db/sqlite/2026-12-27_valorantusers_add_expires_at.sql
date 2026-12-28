-- Not idempotent (SQLite has no ADD COLUMN IF NOT EXISTS): the app adds expires_at idempotently
-- on startup (ITable.CreateTables -> ValorantUsersExtension.EnsureColumns), so no manual step is needed.
ALTER TABLE ValorantUsers ADD COLUMN expires_at TEXT;
