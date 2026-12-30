using Microsoft.Data.Sqlite;
using ValorantApp.Database.Extensions;

namespace ValorantAppTests
{
    [TestClass]
    public class StartupSchemaUpgradeTests
    {
        // Baseline: the manually migrated core schema and the initial outbox, before
        // the startup-managed poll cursor, message_id and won additions.
        private const string LegacySchema = @"
            CREATE TABLE ValorantUsers (val_username TEXT NOT NULL, val_tagname TEXT NOT NULL,
                val_affinity TEXT NOT NULL, val_puuid TEXT NOT NULL PRIMARY KEY, disc_id INTEGER NOT NULL);
            CREATE TABLE ValorantChannelMapping (val_puuid TEXT NOT NULL, disc_channel_id ULONG NOT NULL,
                PRIMARY KEY (val_puuid, disc_channel_id));
            CREATE TABLE Matches (match_index INTEGER PRIMARY KEY AUTOINCREMENT, match_id TEXT UNIQUE NOT NULL,
                map TEXT, mode TEXT, mode_id TEXT, game_length INTEGER NOT NULL DEFAULT 0 CHECK(game_length >= 0),
                game_start INTEGER, game_start_patched_utc INTEGER, rounds_played INTEGER,
                blue_team_rounds_won INTEGER, red_team_rounds_won INTEGER, blue_team_average_rank INTEGER,
                red_team_average_rank INTEGER, blue_team_win BOOLEAN, season_id TEXT);
            CREATE TABLE MatchStats (match_id TEXT NOT NULL, val_puuid TEXT NOT NULL, map TEXT NOT NULL,
                mode TEXT NOT NULL, rounds TINYTINT NOT NULL, character TEXT NOT NULL, rr_change TINYINT,
                double_kills TINYINT NOT NULL, triple_kills TINYINT NOT NULL, quad_kills TINYINT NOT NULL,
                aces TINYINT NOT NULL, kills TINYINT NOT NULL, knife_kills TINYINT NOT NULL,
                deaths TINYINT NOT NULL, knife_deaths TINYINT NOT NULL, assists TINYINT NOT NULL,
                bodyshots REAL NOT NULL, headshots REAL NOT NULL, score SMALLINT NOT NULL, damage SMALLINT NOT NULL,
                c_casts TINYINT NOT NULL, q_casts TINYINT NOT NULL, e_casts TINYINT NOT NULL, x_casts TINYINT NOT NULL,
                damage_to_allies SMALLINT NOT NULL, damage_from_allies SMALLINT NOT NULL,
                game_length INTEGER NOT NULL DEFAULT 0 CHECK(game_length >= 0), game_start_patched TEXT,
                mvp INTEGER NOT NULL DEFAULT 0, current_tier TINYINT, team TEXT, new_tier TINYINT,
                PRIMARY KEY (match_id, val_puuid));
            CREATE TABLE outbox (id INTEGER PRIMARY KEY, kind TEXT NOT NULL, target_channel_id INTEGER NOT NULL,
                payload_json TEXT NOT NULL, dedupe_key TEXT NOT NULL UNIQUE, status TEXT NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0, next_attempt_at TEXT NOT NULL, last_error TEXT,
                created_at TEXT NOT NULL, sent_at TEXT);
            INSERT INTO ValorantUsers VALUES ('Example', 'TEST', 'na', 'fake-player', 123);
            INSERT INTO ValorantChannelMapping VALUES ('fake-player', 456);
            INSERT INTO Matches VALUES (1, 'fake-match', 'Bind', 'Swiftplay', 'mode', 600, 12, 13, 10, 5, 5, 7, 8, 1, 'season');
            INSERT INTO MatchStats VALUES ('fake-match', 'fake-player', 'Bind', 'Swiftplay', 10, 'Jett', 2,
                1, 2, 3, 4, 5, 6, 7, 8, 9, 10.5, 11.5, 12, 13, 14, 15, 16, 17, 18, 19, 600, 'time', 1, 20, 'Blue', 21);
            INSERT INTO outbox VALUES (1, 'recap', 456, '{}', 'fake-key', 'pending', 2, 'next', 'error', 'created', NULL);";

        [TestMethod]
        public void CreateTables_UpgradesLegacyDatabaseTwice_PreservingRowsAndMatchingFreshColumns()
        {
            string legacyString = $"Data Source=legacy-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            string freshString = $"Data Source=fresh-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            using var legacy = new SqliteConnection(legacyString);
            using var fresh = new SqliteConnection(freshString);
            legacy.Open();
            fresh.Open();
            using (var command = new SqliteCommand(LegacySchema, legacy)) command.ExecuteNonQuery();

            string[] oldTables = ["ValorantUsers", "ValorantChannelMapping", "Matches", "MatchStats", "outbox"];
            var oldColumns = oldTables.ToDictionary(table => table, table => Columns(legacy, table));
            var oldRows = oldTables.ToDictionary(table => table, table => Rows(legacy, table, oldColumns[table]));
            Assert.IsTrue(ITable.CreateTables(freshString), "Fresh database setup failed");

            string[] tables = [.. oldTables, "daily_report_status"];
            for (int pass = 1; pass <= 2; pass++)
            {
                Assert.IsTrue(ITable.CreateTables(legacyString), $"Upgrade pass {pass} failed");
                foreach (string table in tables)
                {
                    CollectionAssert.AreEquivalent(Columns(fresh, table), Columns(legacy, table), $"Columns in {table}, pass {pass}");
                }
                foreach (string table in oldTables)
                {
                    CollectionAssert.AreEqual(oldRows[table], Rows(legacy, table, oldColumns[table]), $"Rows in {table}, pass {pass}");
                }
                foreach (string column in new[] { "next_poll_at", "last_polled_at", "is_active", "is_main", "expires_at", "active_since" })
                    CollectionAssert.Contains(Columns(legacy, "ValorantUsers"), column);
                CollectionAssert.Contains(Columns(legacy, "MatchStats"), "won");
                CollectionAssert.Contains(Columns(legacy, "MatchStats"), "party_id");
                CollectionAssert.Contains(Columns(legacy, "MatchStats"), "party_size");
                CollectionAssert.Contains(Columns(legacy, "outbox"), "message_id");
                CollectionAssert.AreEquivalent(new[] { "id", "last_success_unix" }, Columns(legacy, "daily_report_status"));
            }
        }

        private static string[] Columns(SqliteConnection connection, string table)
        {
            using var command = new SqliteCommand($"PRAGMA table_info(\"{table}\")", connection);
            using var reader = command.ExecuteReader();
            var columns = new List<string>();
            while (reader.Read()) columns.Add(reader.GetString(1));
            return columns.ToArray();
        }

        private static string[] Rows(SqliteConnection connection, string table, string[] columns)
        {
            string projection = string.Join(", ", columns.Select(column => $"\"{column}\""));
            using var command = new SqliteCommand($"SELECT {projection} FROM \"{table}\" ORDER BY rowid", connection);
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
            {
                object[] values = new object[reader.FieldCount];
                reader.GetValues(values);
                rows.Add(System.Text.Json.JsonSerializer.Serialize(values));
            }
            return rows.ToArray();
        }
    }
}
