-- Not idempotent (SQLite has no ADD COLUMN IF NOT EXISTS): the app adds these columns idempotently
-- on startup (ITable.CreateTables -> MatchStatsExtension.EnsureColumns), so no manual step is needed.
ALTER TABLE MatchStats ADD COLUMN first_bloods INTEGER;
ALTER TABLE MatchStats ADD COLUMN first_deaths INTEGER;
