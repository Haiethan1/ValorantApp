-- Not idempotent (SQLite has no ADD COLUMN IF NOT EXISTS): the app adds this column idempotently
-- on startup (ITable.CreateTables -> MatchStatsExtension.EnsureColumns), so no manual step is needed.
ALTER TABLE MatchStats ADD COLUMN clutches INTEGER;
