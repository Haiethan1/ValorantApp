CREATE TABLE IF NOT EXISTS outbox (
    id                INTEGER PRIMARY KEY,
    kind              TEXT NOT NULL,
    target_channel_id INTEGER NOT NULL,
    payload_json      TEXT NOT NULL,
    dedupe_key        TEXT NOT NULL UNIQUE,
    status            TEXT NOT NULL,
    attempts          INTEGER NOT NULL DEFAULT 0,
    next_attempt_at   TEXT NOT NULL,
    last_error        TEXT,
    created_at        TEXT NOT NULL,
    sent_at           TEXT
);

CREATE INDEX IF NOT EXISTS ix_outbox_due ON outbox (status, next_attempt_at);
