-- Not idempotent (SQLite has no ADD COLUMN IF NOT EXISTS): the app adds message_id idempotently
-- on startup (ITable.CreateTables -> OutboxExtension.EnsureColumns), so no manual step is needed.
ALTER TABLE outbox ADD COLUMN message_id INTEGER;
