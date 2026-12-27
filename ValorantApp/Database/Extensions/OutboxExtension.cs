using Microsoft.Data.Sqlite;
using System.Globalization;
using ValorantApp.Database.Tables;

namespace ValorantApp.Database.Extensions
{
    public class OutboxExtension : BaseTable
    {
        private static long _mutationVersion;
        internal static long MutationVersion => Interlocked.Read(ref _mutationVersion);

        public OutboxExtension() { }

        public new static string CreateTable()
        {
            return
                @"CREATE TABLE IF NOT EXISTS outbox (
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
                    sent_at           TEXT,
                    message_id        INTEGER
                );
                CREATE INDEX IF NOT EXISTS ix_outbox_due ON outbox (status, next_attempt_at);";
        }

        /// <summary>
        /// Idempotently adds columns introduced after the initial outbox schema so older SQLite databases upgrade on startup.
        /// </summary>
        public static void EnsureColumns(SqliteConnection connection)
        {
            HashSet<string> existing = new(StringComparer.OrdinalIgnoreCase);
            using (SqliteCommand pragma = new("PRAGMA table_info(outbox);", connection))
            using (SqliteDataReader reader = pragma.ExecuteReader())
            {
                int nameOrdinal = reader.GetOrdinal("name");
                while (reader.Read())
                {
                    existing.Add(reader.GetString(nameOrdinal));
                }
            }

            (string Name, string Definition)[] columns =
            [
                ("message_id", "INTEGER"),
            ];

            foreach ((string name, string definition) in columns)
            {
                if (existing.Contains(name))
                {
                    continue;
                }

                using SqliteCommand alter = new($"ALTER TABLE outbox ADD COLUMN {name} {definition};", connection);
                alter.ExecuteNonQuery();
            }
        }

        public static string FormatUtc(DateTime utc) => utc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

        public static bool InsertRow(Outbox row)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            return InsertRow(connection, null, row);
        }

        public static int InsertRows(IEnumerable<Outbox> rows)
        {
            int inserted = 0;
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            foreach (Outbox row in rows)
            {
                if (InsertRow(connection, transaction, row))
                {
                    inserted++;
                }
            }
            transaction.Commit();
            if (inserted > 0) Interlocked.Increment(ref _mutationVersion);
            return inserted;
        }

        /// <summary>
        /// Writes a match, its stats and its outbox rows in one transaction, and returns the recap rows that could not be written.
        /// A failed recap row is left out and the rest are still written. Any other failure throws and nothing is stored (#346).
        /// </summary>
        public static List<(Outbox Row, Exception Error)> InsertRecaps(IReadOnlyList<Outbox> recaps, Outbox? rrUpdate, Matches? match = null, IReadOnlyList<MatchStats>? stats = null)
        {
            List<Outbox> pending = recaps.ToList();
            List<(Outbox Row, Exception Error)> failures = new();
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            // A failed recap can roll the whole transaction back, so each failure starts over without that row.
            while (true)
            {
                int inserted = 0;
                Outbox? failed = null;
                using SqliteTransaction transaction = connection.BeginTransaction();

                if (match != null)
                {
                    MatchesExtension.InsertRow(connection, transaction, match);
                }
                foreach (MatchStats playerStats in stats ?? [])
                {
                    MatchStatsExtension.InsertRow(connection, transaction, playerStats);
                }

                foreach (Outbox recap in pending)
                {
                    try
                    {
                        if (InsertRow(connection, transaction, recap))
                        {
                            inserted++;
                        }
                    }
                    catch (Exception ex)
                    {
                        failures.Add((recap, ex));
                        failed = recap;
                        break;
                    }
                }

                if (failed != null)
                {
                    pending.Remove(failed);
                    continue;
                }

                if (rrUpdate != null && InsertRow(connection, transaction, rrUpdate))
                {
                    inserted++;
                }

                transaction.Commit();
                if (inserted > 0) Interlocked.Increment(ref _mutationVersion);
                return failures;
            }
        }

        private static bool InsertRow(SqliteConnection connection, SqliteTransaction? transaction, Outbox row)
        {
            const string sql =
                @"INSERT INTO outbox (kind, target_channel_id, payload_json, dedupe_key, status, attempts, next_attempt_at, last_error, created_at, sent_at, message_id)
                VALUES (@kind, @target_channel_id, @payload_json, @dedupe_key, @status, @attempts, @next_attempt_at, @last_error, @created_at, @sent_at, @message_id)
                ON CONFLICT(dedupe_key) DO NOTHING;";

            using SqliteCommand command = new(sql, connection, transaction);
            command.Parameters.AddWithValue("@kind", row.Kind);
            command.Parameters.AddWithValue("@target_channel_id", (long)row.Target_channel_id);
            command.Parameters.AddWithValue("@payload_json", row.Payload_json);
            command.Parameters.AddWithValue("@dedupe_key", row.Dedupe_key);
            command.Parameters.AddWithValue("@status", row.Status);
            command.Parameters.AddWithValue("@attempts", row.Attempts);
            command.Parameters.AddWithValue("@next_attempt_at", row.Next_attempt_at);
            command.Parameters.AddWithValue("@last_error", (object?)row.Last_error ?? DBNull.Value);
            command.Parameters.AddWithValue("@created_at", row.Created_at);
            command.Parameters.AddWithValue("@sent_at", (object?)row.Sent_at ?? DBNull.Value);
            command.Parameters.AddWithValue("@message_id", row.Message_id.HasValue ? (object)(long)row.Message_id.Value : DBNull.Value);

            bool inserted = command.ExecuteNonQuery() > 0;
            if (inserted && transaction == null) Interlocked.Increment(ref _mutationVersion);
            return inserted;
        }

        /// <summary>
        /// Claims the oldest due pending row, or reclaims a row stuck in 'sending' past its lease timeout.
        /// Any expired 'sending' row that already reached its attempt limit is marked 'dead'. So is a due 'pending' rr_update row
        /// (a shutdown can cancel its last attempt), or it would never be claimed or pruned.
        /// </summary>
        public static Outbox? ClaimNextDueRow(DateTime nowUtc, TimeSpan leaseTimeout, int maxAttempts, int rrUpdateMaxAttempts = 40)
        {
            string nowIso = FormatUtc(nowUtc);
            string leaseUntilIso = FormatUtc(nowUtc.Add(leaseTimeout));

            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteTransaction transaction = connection.BeginTransaction();

            const string expireOverLimitSql =
                @"UPDATE outbox
                SET status = @dead,
                    last_error = COALESCE(last_error, 'Exceeded max attempts while sending')
                WHERE (status = @sending OR (status = @pending AND kind = @rrUpdate))
                  AND next_attempt_at <= @now
                  AND attempts >= CASE WHEN kind = @rrUpdate THEN @rrUpdateMaxAttempts ELSE @maxAttempts END;";
            using (SqliteCommand expireCmd = new(expireOverLimitSql, connection, transaction))
            {
                expireCmd.Parameters.AddWithValue("@dead", Outbox.StatusDead);
                expireCmd.Parameters.AddWithValue("@sending", Outbox.StatusSending);
                expireCmd.Parameters.AddWithValue("@pending", Outbox.StatusPending);
                expireCmd.Parameters.AddWithValue("@now", nowIso);
                expireCmd.Parameters.AddWithValue("@rrUpdate", Outbox.KindRrUpdate);
                expireCmd.Parameters.AddWithValue("@rrUpdateMaxAttempts", rrUpdateMaxAttempts);
                expireCmd.Parameters.AddWithValue("@maxAttempts", maxAttempts);
                expireCmd.ExecuteNonQuery();
            }

            const string claimSql =
                @"UPDATE outbox
                SET status = @sending,
                    attempts = attempts + 1,
                    next_attempt_at = @leaseUntil
                WHERE id = (
                    SELECT id FROM outbox
                    WHERE ((status = @pending AND next_attempt_at <= @now)
                        OR (status = @sending AND next_attempt_at <= @now))
                      AND attempts < CASE WHEN kind = @rrUpdate THEN @rrUpdateMaxAttempts ELSE @maxAttempts END
                    ORDER BY (kind = @rrUpdate) ASC, next_attempt_at ASC, id ASC
                    LIMIT 1
                )
                RETURNING id, kind, target_channel_id, payload_json, dedupe_key, status, attempts, next_attempt_at, last_error, created_at, sent_at, message_id;";

            using SqliteCommand claimCmd = new(claimSql, connection, transaction);
            claimCmd.Parameters.AddWithValue("@sending", Outbox.StatusSending);
            claimCmd.Parameters.AddWithValue("@pending", Outbox.StatusPending);
            claimCmd.Parameters.AddWithValue("@leaseUntil", leaseUntilIso);
            claimCmd.Parameters.AddWithValue("@now", nowIso);
            claimCmd.Parameters.AddWithValue("@rrUpdate", Outbox.KindRrUpdate);
            claimCmd.Parameters.AddWithValue("@rrUpdateMaxAttempts", rrUpdateMaxAttempts);
            claimCmd.Parameters.AddWithValue("@maxAttempts", maxAttempts);

            Outbox? claimed = null;
            using (SqliteDataReader reader = claimCmd.ExecuteReader())
            {
                if (reader.Read())
                {
                    claimed = Outbox.CreateFromRow(reader);
                }
            }

            transaction.Commit();
            Interlocked.Increment(ref _mutationVersion);
            return claimed;
        }

        public static bool MarkSent(long id, int attempts, DateTime sentAtUtc, ulong? messageId = null)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            const string sql =
                @"UPDATE outbox
                SET status = @sent,
                    sent_at = @sentAt,
                    message_id = @messageId,
                    last_error = NULL
                WHERE id = @id
                  AND status = @sending
                  AND attempts = @attempts;";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@sent", Outbox.StatusSent);
            command.Parameters.AddWithValue("@sending", Outbox.StatusSending);
            command.Parameters.AddWithValue("@sentAt", FormatUtc(sentAtUtc));
            command.Parameters.AddWithValue("@messageId", messageId.HasValue ? (object)(long)messageId.Value : DBNull.Value);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@attempts", attempts);
            bool updated = command.ExecuteNonQuery() > 0;
            if (updated) Interlocked.Increment(ref _mutationVersion);
            return updated;
        }

        public static bool UpdatePayload(long id, string payloadJson)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            const string sql =
                @"UPDATE outbox
                SET payload_json = @payloadJson
                WHERE id = @id;";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@payloadJson", payloadJson);
            command.Parameters.AddWithValue("@id", id);
            bool updated = command.ExecuteNonQuery() > 0;
            if (updated) Interlocked.Increment(ref _mutationVersion);
            return updated;
        }

        public static bool MarkRetry(long id, int attempts, DateTime nextAttemptAtUtc, string lastError)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            const string sql =
                @"UPDATE outbox
                SET status = @pending,
                    next_attempt_at = @nextAttemptAt,
                    last_error = @lastError
                WHERE id = @id
                  AND status = @sending
                  AND attempts = @attempts;";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@pending", Outbox.StatusPending);
            command.Parameters.AddWithValue("@sending", Outbox.StatusSending);
            command.Parameters.AddWithValue("@nextAttemptAt", FormatUtc(nextAttemptAtUtc));
            command.Parameters.AddWithValue("@lastError", lastError);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@attempts", attempts);
            bool updated = command.ExecuteNonQuery() > 0;
            if (updated) Interlocked.Increment(ref _mutationVersion);
            return updated;
        }

        public static bool MarkDead(long id, int attempts, string lastError)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            const string sql =
                @"UPDATE outbox
                SET status = @dead,
                    last_error = @lastError
                WHERE id = @id
                  AND status = @sending
                  AND attempts = @attempts;";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@dead", Outbox.StatusDead);
            command.Parameters.AddWithValue("@sending", Outbox.StatusSending);
            command.Parameters.AddWithValue("@lastError", lastError);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@attempts", attempts);
            bool updated = command.ExecuteNonQuery() > 0;
            if (updated) Interlocked.Increment(ref _mutationVersion);
            return updated;
        }

        public static (long PendingCount, double OldestPendingAgeSeconds) GetPendingStats(DateTime nowUtc)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            const string sql =
                @"SELECT COUNT(*), MIN(created_at)
                FROM outbox
                WHERE status = @pending
                  AND kind <> @rrUpdate;";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@pending", Outbox.StatusPending);
            command.Parameters.AddWithValue("@rrUpdate", Outbox.KindRrUpdate);

            using SqliteDataReader reader = command.ExecuteReader();
            if (!reader.Read())
            {
                return (0, 0.0);
            }

            long count = reader.GetInt64(0);
            if (count == 0 || reader.IsDBNull(1))
            {
                return (0, 0.0);
            }

            string oldestCreatedStr = reader.GetString(1);
            if (DateTime.TryParse(oldestCreatedStr, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime oldestCreatedUtc))
            {
                double age = (nowUtc.ToUniversalTime() - oldestCreatedUtc).TotalSeconds;
                return (count, age > 0 ? age : 0.0);
            }

            return (count, 0.0);
        }

        public static Outbox? GetByDedupeKey(string dedupeKey)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            const string sql = "SELECT * FROM outbox WHERE dedupe_key = @dedupe_key;";
            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@dedupe_key", dedupeKey);

            using SqliteDataReader reader = command.ExecuteReader();
            return reader.Read() ? Outbox.CreateFromRow(reader) : null;
        }

        public static List<Outbox> GetAllRows()
        {
            List<Outbox> rows = new();
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            const string sql = "SELECT * FROM outbox ORDER BY id ASC;";
            using SqliteCommand command = new(sql, connection);
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(Outbox.CreateFromRow(reader));
            }

            return rows;
        }

        public static int DeleteAllRows()
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteCommand command = new("DELETE FROM outbox;", connection);
            int deleted = command.ExecuteNonQuery();
            if (deleted > 0) Interlocked.Increment(ref _mutationVersion);
            return deleted;
        }

        public static int PruneSent(DateTime nowUtc, TimeSpan olderThan)
        {
            string cutoffIso = FormatUtc(nowUtc.ToUniversalTime() - olderThan);
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            const string sql =
                @"DELETE FROM outbox
                WHERE status = @sent
                  AND sent_at IS NOT NULL
                  AND sent_at < @cutoff;";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@sent", Outbox.StatusSent);
            command.Parameters.AddWithValue("@cutoff", cutoffIso);

            int deleted = command.ExecuteNonQuery();
            if (deleted > 0) Interlocked.Increment(ref _mutationVersion);
            return deleted;
        }

        /// <summary>Deletes 'dead' rows (gave up after the max attempts) created more than <paramref name="olderThan"/> ago, so they stay for a human to look at but not forever (#300).</summary>
        public static int PruneDead(DateTime nowUtc, TimeSpan olderThan)
        {
            string cutoffIso = FormatUtc(nowUtc.ToUniversalTime() - olderThan);
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            const string sql =
                @"DELETE FROM outbox
                WHERE status = @dead
                  AND created_at < @cutoff;";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@dead", Outbox.StatusDead);
            command.Parameters.AddWithValue("@cutoff", cutoffIso);

            int deleted = command.ExecuteNonQuery();
            if (deleted > 0) Interlocked.Increment(ref _mutationVersion);
            return deleted;
        }

        internal static void NotifyMutated() => Interlocked.Increment(ref _mutationVersion);
    }
}
