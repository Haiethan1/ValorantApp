using Microsoft.Data.Sqlite;

namespace ValorantApp.Database.Extensions
{
    /// <summary>
    /// When the daily report last completed (#319). One row, so it never needs pruning. Written by the
    /// `daily-report` CronJob and read by the bot's metric.
    /// </summary>
    public class DailyReportStatusExtension : BaseTable
    {
        public new static string CreateTable()
        {
            return
                @"CREATE TABLE IF NOT EXISTS daily_report_status (
                    id                INTEGER PRIMARY KEY CHECK (id = 1),
                    last_success_unix INTEGER NOT NULL
                );";
        }

        /// <summary>Gives a database with no report yet a starting value; an existing one is kept.</summary>
        public static void SeedLastSuccess(long unixSeconds) =>
            Write("INSERT OR IGNORE INTO daily_report_status (id, last_success_unix) VALUES (1, @value);", unixSeconds);

        public static void SetLastSuccess(long unixSeconds) =>
            Write(
                @"INSERT INTO daily_report_status (id, last_success_unix) VALUES (1, @value)
                ON CONFLICT(id) DO UPDATE SET last_success_unix = excluded.last_success_unix;",
                unixSeconds);

        public static long? GetLastSuccess()
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteCommand command = new("SELECT last_success_unix FROM daily_report_status WHERE id = 1;", connection);
            return command.ExecuteScalar() is long value ? value : null;
        }

        private static void Write(string sql, long unixSeconds)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@value", unixSeconds);
            command.ExecuteNonQuery();
        }
    }
}
