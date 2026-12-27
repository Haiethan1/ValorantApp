-- Not idempotent: the app adds these columns idempotently at startup.
ALTER TABLE MatchStats ADD COLUMN party_id TEXT;
ALTER TABLE MatchStats ADD COLUMN party_size INTEGER;
