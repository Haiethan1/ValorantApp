using Microsoft.Data.Sqlite;

namespace ValorantApp.Database.Extensions
{
    /// <summary>
    /// Development/test helpers. Not used by the production flow. Used by the dev-only /devdeletematch
    /// command and by tests to "forget" a match so the poller re-processes it.
    /// </summary>
    public class DevToolsExtension : BaseTable
    {
        public DevToolsExtension() { }

        /// <summary>Most recent stored match (by game start) for a player, or null if none.</summary>
        public static string? GetLatestMatchIdForUser(string puuid)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            string sql =
                @"SELECT s.match_id FROM MatchStats s
                JOIN Matches m ON m.match_id = s.match_id
                WHERE s.val_puuid = @val_puuid
                ORDER BY m.game_start DESC
                LIMIT 1";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@val_puuid", puuid);

            return command.ExecuteScalar() as string;
        }

        /// <summary>
        /// Deletes a match from SQLite (MatchStats + Matches).
        /// Returns true if the Matches row existed in SQLite.
        /// </summary>
        public static bool DeleteMatchEverywhere(string matchId)
        {
            int matchesDeleted;
            using (SqliteConnection connection = new(connectionString))
            {
                connection.Open();
                using SqliteTransaction transaction = connection.BeginTransaction();

                using SqliteCommand deleteStats = new("DELETE FROM MatchStats WHERE match_id = @match_id", connection, transaction);
                deleteStats.Parameters.AddWithValue("@match_id", matchId);
                deleteStats.ExecuteNonQuery();

                using SqliteCommand deleteMatch = new("DELETE FROM Matches WHERE match_id = @match_id", connection, transaction);
                deleteMatch.Parameters.AddWithValue("@match_id", matchId);
                matchesDeleted = deleteMatch.ExecuteNonQuery();

                transaction.Commit();
            }

            return matchesDeleted > 0;
        }
    }
}
