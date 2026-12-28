using System.Globalization;
using Microsoft.Data.Sqlite;
using ValorantApp.Database.Tables;

namespace ValorantApp.Database.Extensions
{
    public class ValorantUsersExtension : BaseTable
    {
        public ValorantUsersExtension() { }

        public new static string CreateTable()
        {
            string createTableQuery =
                @"CREATE TABLE IF NOT EXISTS ValorantUsers (
                    val_username TEXT NOT NULL,
                    val_tagname TEXT NOT NULL,
                    val_affinity TEXT NOT NULL,
                    val_puuid TEXT NOT NULL,
                    disc_id INTEGER NOT NULL,
                    next_poll_at TEXT,
                    last_polled_at TEXT,
                    is_active INTEGER NOT NULL DEFAULT 1,
                    is_main INTEGER NOT NULL DEFAULT 1,
                    expires_at TEXT,
                    active_since TEXT,
                    PRIMARY KEY (val_puuid)
                );";

            return createTableQuery;
        }

        /// <summary>
        /// Idempotently adds the poll-cursor columns (#202) to an existing ValorantUsers table
        /// so older SQLite databases upgrade cleanly on startup.
        /// </summary>
        public static void EnsureColumns(SqliteConnection connection)
        {
            HashSet<string> existing = new(StringComparer.OrdinalIgnoreCase);
            using (SqliteCommand pragma = new("PRAGMA table_info(ValorantUsers);", connection))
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
                ("next_poll_at", "TEXT"),
                ("last_polled_at", "TEXT"),
                ("is_active", "INTEGER NOT NULL DEFAULT 1"),
                ("is_main", "INTEGER NOT NULL DEFAULT 1"),
                ("expires_at", "TEXT"),
                ("active_since", "TEXT"),
            ];

            foreach ((string name, string definition) in columns)
            {
                if (existing.Contains(name))
                {
                    continue;
                }

                using SqliteCommand alter = new($"ALTER TABLE ValorantUsers ADD COLUMN {name} {definition};", connection);
                alter.ExecuteNonQuery();
            }
        }

        public static bool InsertRow(ValorantUsers user)
        {
            using SqliteConnection connection = new SqliteConnection(connectionString);
            connection.Open();
            string InsertRowQuery =
                @"INSERT OR IGNORE INTO ValorantUsers (val_username, val_tagname, val_affinity, val_puuid, disc_id, next_poll_at, last_polled_at, is_active, is_main, expires_at, active_since)
                VALUES (@val_username, @val_tagname, @val_affinity, @val_puuid, @disc_id, @next_poll_at, @last_polled_at, @is_active, @is_main, @expires_at, @active_since)";

            using SqliteCommand insertCommand = new SqliteCommand(InsertRowQuery, connection);
            insertCommand.Parameters.AddWithValue("@val_username", user.Val_username);
            insertCommand.Parameters.AddWithValue("@val_tagname", user.Val_tagname);
            insertCommand.Parameters.AddWithValue("@val_affinity", user.Val_affinity);
            insertCommand.Parameters.AddWithValue("@val_puuid", user.Val_puuid);
            insertCommand.Parameters.AddWithValue("@disc_id", user.Disc_id);
            insertCommand.Parameters.AddWithValue("@next_poll_at", FormatUtcOrNull(user.Next_poll_at));
            insertCommand.Parameters.AddWithValue("@last_polled_at", FormatUtcOrNull(user.Last_polled_at));
            insertCommand.Parameters.AddWithValue("@is_active", user.Is_active ? 1 : 0);
            insertCommand.Parameters.AddWithValue("@is_main", user.Is_main ? 1 : 0);
            insertCommand.Parameters.AddWithValue("@expires_at", FormatUtcOrNull(user.Expires_at));
            insertCommand.Parameters.AddWithValue("@active_since", FormatUtcOrNull(user.Active_since));
            int result = insertCommand.ExecuteNonQuery();
            connection.Close();

            return result > 0;
        }

        private static object FormatUtcOrNull(DateTime? value)
        {
            return value.HasValue
                ? value.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                : DBNull.Value;
        }

        public static bool UpdateRow(ValorantUsers updatedUser)
        {
            using SqliteConnection connection = new SqliteConnection(connectionString);
            connection.Open();
            string UpdateRowQuery =
                @"UPDATE ValorantUsers SET val_username = @val_username, val_tagname = @val_tagname, val_affinity = @val_affinity, disc_id = @disc_id
                WHERE val_puuid = @oldPuuid";

            using SqliteCommand insertCommand = new SqliteCommand(UpdateRowQuery, connection);
            insertCommand.Parameters.AddWithValue("@val_username", updatedUser.Val_username);
            insertCommand.Parameters.AddWithValue("@val_tagname", updatedUser.Val_tagname);
            insertCommand.Parameters.AddWithValue("@val_affinity", updatedUser.Val_affinity);
            insertCommand.Parameters.AddWithValue("@oldPuuid", updatedUser.Val_puuid);
            insertCommand.Parameters.AddWithValue("@disc_id", updatedUser.Disc_id);
            int result = insertCommand.ExecuteNonQuery();
            connection.Close();

            return result > 0;
        }

        public static void ExpireDue(DateTime nowUtc)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteCommand command = new("UPDATE ValorantUsers SET is_active = 0 WHERE expires_at IS NOT NULL AND expires_at <= @now", connection);
            command.Parameters.AddWithValue("@now", FormatUtcOrNull(nowUtc));
            command.ExecuteNonQuery();
        }

        public static void SetDuration(string puuid, DateTime? expiresAt, bool resetCursor, DateTime nowUtc)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteCommand command = new(@"UPDATE ValorantUsers SET expires_at = @expires_at, is_active = 1,
                active_since = CASE WHEN @reset = 1 THEN @now ELSE active_since END,
                next_poll_at = CASE WHEN @reset = 1 THEN NULL ELSE next_poll_at END,
                last_polled_at = CASE WHEN @reset = 1 THEN NULL ELSE last_polled_at END WHERE val_puuid = @puuid", connection);
            command.Parameters.AddWithValue("@expires_at", FormatUtcOrNull(expiresAt));
            command.Parameters.AddWithValue("@reset", resetCursor ? 1 : 0);
            command.Parameters.AddWithValue("@now", FormatUtcOrNull(nowUtc));
            command.Parameters.AddWithValue("@puuid", puuid);
            command.ExecuteNonQuery();
        }

        public static ValorantUsers? GetRow(string puuid)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            string sql = "SELECT * FROM ValorantUsers WHERE val_puuid = @val_puuid";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@val_puuid", puuid);

            using SqliteDataReader reader = command.ExecuteReader();

            if (!reader.Read())
            {
                return null;
            }

            return ValorantUsers.CreateFromRow(reader);
        }

        public static ValorantUsers? GetRowDiscordId(ulong id)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            string sql = "SELECT * FROM ValorantUsers WHERE disc_id = @disc_id AND (expires_at IS NULL OR is_active = 1) ORDER BY (expires_at IS NOT NULL), rowid LIMIT 1";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@disc_id", id);

            using SqliteDataReader reader = command.ExecuteReader();

            if (!reader.Read())
            {
                return null;
            }

            return ValorantUsers.CreateFromRow(reader);
        }

        public static bool DeleteRow(string puuid, ulong discId)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            string query = "DELETE FROM ValorantUsers WHERE val_puuid = @val_puuid AND disc_id = @disc_id";

            using SqliteCommand command = new(query, connection);
            command.Parameters.AddWithValue("@val_puuid", puuid);
            command.Parameters.AddWithValue("@disc_id", discId);
            int result = command.ExecuteNonQuery();
            connection.Close();

            return result > 0;
        }

        public static List<ValorantUsers> GetAllRows()
        {
            List<ValorantUsers> users = new List<ValorantUsers>();

            using (SqliteConnection connection = new(connectionString))
            {
                connection.Open();

                string sql = "SELECT * FROM ValorantUsers";

                using SqliteCommand command = new SqliteCommand(sql, connection);
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read())
                {
                    users.Add(ValorantUsers.CreateFromRow(reader));
                }
            }

            return users;
        }

        /// <summary>
        /// Selects up to <paramref name="limit"/> active users ordered by most overdue (<c>next_poll_at</c> NULLs first,
        /// then oldest <c>next_poll_at</c>, then <c>rowid</c>). Inactive users (<c>is_active = 0</c>, #43) are skipped.
        /// </summary>
        public static List<ValorantUsers> GetNextUsersToPoll(int limit)
        {
            List<ValorantUsers> users = new List<ValorantUsers>();

            using (SqliteConnection connection = new(connectionString))
            {
                connection.Open();

                string sql =
                    @"SELECT * FROM ValorantUsers
                    WHERE is_active = 1
                    ORDER BY (next_poll_at IS NOT NULL), next_poll_at ASC, rowid ASC
                    LIMIT @limit";

                using SqliteCommand command = new SqliteCommand(sql, connection);
                command.Parameters.AddWithValue("@limit", limit);
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read())
                {
                    users.Add(ValorantUsers.CreateFromRow(reader));
                }
            }

            return users;
        }

        public static int GetActiveUserCount()
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            string sql = "SELECT COUNT(*) FROM ValorantUsers WHERE is_active = 1";
            using SqliteCommand command = new SqliteCommand(sql, connection);
            return Convert.ToInt32(command.ExecuteScalar());
        }

        public static void UpdatePollCursor(IEnumerable<string> puuids, DateTime lastPolledAtUtc, DateTime nextPollAtUtc)
        {
            string lastPolledStr = lastPolledAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            DateTime baseNextPollAt = nextPollAtUtc.ToUniversalTime();

            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteTransaction transaction = connection.BeginTransaction();

            // Keep next_poll_at strictly monotonic across batches even when the clock is frozen
            // (test mode / replay), and strictly increasing per user within the batch so ORDER BY
            // preserves exact FIFO order across cycles.
            using (SqliteCommand maxCmd = new("SELECT MAX(next_poll_at) FROM ValorantUsers WHERE next_poll_at IS NOT NULL", connection, transaction))
            {
                object? maxObj = maxCmd.ExecuteScalar();
                if (maxObj is string maxStr && !string.IsNullOrEmpty(maxStr))
                {
                    DateTime maxExisting = DateTime.Parse(maxStr, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                    if (maxExisting >= baseNextPollAt)
                    {
                        baseNextPollAt = maxExisting.AddTicks(1);
                    }
                }
            }

            string sql =
                @"UPDATE ValorantUsers
                SET last_polled_at = @last_polled_at, next_poll_at = @next_poll_at
                WHERE val_puuid = @val_puuid";

            using SqliteCommand command = new SqliteCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("@last_polled_at", lastPolledStr);
            SqliteParameter nextPollParam = command.Parameters.Add("@next_poll_at", SqliteType.Text);
            SqliteParameter puuidParam = command.Parameters.Add("@val_puuid", SqliteType.Text);

            int index = 0;
            foreach (string puuid in puuids)
            {
                nextPollParam.Value = baseNextPollAt.AddTicks(index++).ToString("O", CultureInfo.InvariantCulture);
                puuidParam.Value = puuid;
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }
}
