-- #319: when the daily report last completed. The app also creates this at startup.
CREATE TABLE IF NOT EXISTS daily_report_status (
    id                INTEGER PRIMARY KEY CHECK (id = 1),
    last_success_unix INTEGER NOT NULL
);
