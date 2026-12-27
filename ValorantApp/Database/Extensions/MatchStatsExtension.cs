using Microsoft.Data.Sqlite;
using System.Globalization;
using ValorantApp.Database.Tables;
using ValorantApp.GenericExtensions;
using ValorantApp.HenrikJson;
using ValorantApp.Valorant.Enums;

namespace ValorantApp.Database.Extensions
{
    public class MatchStatsExtension : BaseTable
    {
        public MatchStatsExtension() { }

        public new static string CreateTable()
        {
            string createTableQuery =
                @"CREATE TABLE IF NOT EXISTS MatchStats (
                    match_id TEXT NOT NULL,
                    val_puuid TEXT NOT NULL,
                    map TEXT NOT NULL,
                    mode TEXT NOT NULL,
                    rounds TINYTINT NOT NULL,
                    character TEXT NOT NULL,
                    rr_change TINYINT,
                    double_kills TINYINT NOT NULL,
                    triple_kills TINYINT NOT NULL,
                    quad_kills TINYINT NOT NULL,
                    aces TINYINT NOT NULL,
                    kills TINYINT NOT NULL,
                    knife_kills TINYINT NOT NULL,
                    deaths TINYINT NOT NULL,
                    knife_deaths TINYINT NOT NULL,
                    assists TINYINT NOT NULL,
                    bodyshots REAL NOT NULL,
                    headshots REAL NOT NULL,
                    score SMALLINT NOT NULL,
                    damage SMALLINT NOT NULL,
                    c_casts TINYINT NOT NULL,
                    q_casts TINYINT NOT NULL,
                    e_casts TINYINT NOT NULL,
                    x_casts TINYINT NOT NULL,
                    damage_to_allies SMALLINT NOT NULL,
                    damage_from_allies SMALLINT NOT NULL,
                    game_length INTEGER NOT NULL DEFAULT 0 CHECK(game_length >= 0),
                    game_start_patched TEXT,
                    mvp INTEGER NOT NULL DEFAULT 0,
                    current_tier TINYINT,
                    team TEXT,
                    new_tier TINYINT,
                    won INTEGER,
                    first_bloods INTEGER,
                    first_deaths INTEGER,
                    clutches INTEGER,
                    party_id TEXT,
                    party_size INTEGER,
                    PRIMARY KEY (match_id, val_puuid)
                );";

            return createTableQuery;
        }

        public static void EnsureColumns(SqliteConnection connection)
        {
            HashSet<string> existing = new(StringComparer.OrdinalIgnoreCase);
            using (SqliteCommand pragma = new("PRAGMA table_info(MatchStats);", connection))
            using (SqliteDataReader reader = pragma.ExecuteReader())
            {
                int nameOrdinal = reader.GetOrdinal("name");
                while (reader.Read())
                {
                    existing.Add(reader.GetString(nameOrdinal));
                }
            }

            if (!existing.Contains("won"))
            {
                using SqliteCommand alter = new("ALTER TABLE MatchStats ADD COLUMN won INTEGER;", connection);
                alter.ExecuteNonQuery();
            }
            if (!existing.Contains("party_id"))
            {
                using SqliteCommand alter = new("ALTER TABLE MatchStats ADD COLUMN party_id TEXT;", connection);
                alter.ExecuteNonQuery();
            }
            foreach (string column in new[] { "first_bloods", "first_deaths", "clutches", "party_size" })
            {
                if (!existing.Contains(column))
                {
                    using SqliteCommand alter = new($"ALTER TABLE MatchStats ADD COLUMN {column} INTEGER;", connection);
                    alter.ExecuteNonQuery();
                }
            }
        }

        public static void InsertRow(MatchStats matchStats)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            InsertRow(connection, null, matchStats);
        }

        internal static void InsertRow(SqliteConnection connection, SqliteTransaction? transaction, MatchStats matchStats)
        {
            string InsertRowQuery =
                @"INSERT OR IGNORE INTO MatchStats (
                    match_id, val_puuid, map, mode, rounds, character,
                    rr_change, double_kills, triple_kills, quad_kills, aces, kills, knife_kills, 
                    deaths, knife_deaths, assists, bodyshots, headshots, score, damage,
                    c_casts, q_casts, e_casts, x_casts, damage_to_allies, damage_from_allies, game_length, game_start_patched, 
                    mvp, current_tier, team, new_tier, won, first_bloods, first_deaths, clutches, party_id, party_size
                ) 
                VALUES (
                    @Match_id, @Val_puuid, @Map, @Mode, @Rounds, @Character, 
                    @Rr_change, @Double_kills, @Triple_kills, @Quad_kills, @Aces, @Kills, @Knife_kills,
                    @Deaths, @Knife_deaths, @Assists, @Bodyshots, @Headshots, @Score, @Damage, 
                    @C_casts, @Q_casts, @E_casts, @X_casts, @Damage_to_allies, @Damage_from_allies, @Game_length, @Game_start_patched, 
                    @MVP, @Current_tier, @Team, @New_tier, @Won, @First_bloods, @First_deaths, @Clutches, @Party_id, @Party_size
                )";

            using SqliteCommand command = new SqliteCommand(InsertRowQuery, connection, transaction);
            command.Parameters.AddWithValue("@Match_id", matchStats.Match_id);
            command.Parameters.AddWithValue("@Val_puuid", matchStats.Val_puuid);
            command.Parameters.AddWithValue("@Map", matchStats.Map);
            command.Parameters.AddWithValue("@Mode", matchStats.Mode);
            command.Parameters.AddWithValue("@Rounds", matchStats.Rounds);
            command.Parameters.AddWithValue("@Character", matchStats.Character);
            command.Parameters.AddWithValue("@Rr_change", matchStats.Rr_change);
            command.Parameters.AddWithValue("@Double_kills", matchStats.Double_Kills);
            command.Parameters.AddWithValue("@Triple_kills", matchStats.Triple_Kills);
            command.Parameters.AddWithValue("@Quad_kills", matchStats.Quad_Kills);
            command.Parameters.AddWithValue("@Aces", matchStats.Aces);
            command.Parameters.AddWithValue("@Kills", matchStats.Kills);
            command.Parameters.AddWithValue("@Knife_kills", matchStats.Knife_Kills);
            command.Parameters.AddWithValue("@Deaths", matchStats.Deaths);
            command.Parameters.AddWithValue("@Knife_deaths", matchStats.Knife_Deaths);
            command.Parameters.AddWithValue("@Assists", matchStats.Assists);
            command.Parameters.AddWithValue("@Bodyshots", matchStats.Bodyshots);
            command.Parameters.AddWithValue("@Headshots", matchStats.Headshots);
            command.Parameters.AddWithValue("@Score", matchStats.Score);
            command.Parameters.AddWithValue("@Damage", matchStats.Damage);
            command.Parameters.AddWithValue("@C_casts", matchStats.C_casts);
            command.Parameters.AddWithValue("@Q_casts", matchStats.Q_casts);
            command.Parameters.AddWithValue("@E_casts", matchStats.E_casts);
            command.Parameters.AddWithValue("@X_casts", matchStats.X_casts);
            command.Parameters.AddWithValue("@Damage_to_allies", matchStats.Damage_To_Allies);
            command.Parameters.AddWithValue("@Damage_from_allies", matchStats.Damage_From_Allies);
            command.Parameters.AddWithValue("@Game_length", matchStats.Game_Length);
            command.Parameters.AddWithValue("@Game_start_patched", matchStats.Game_Start_Patched);
            command.Parameters.AddWithValue("@MVP", matchStats.MVP);
            command.Parameters.AddWithValue("@Current_tier", matchStats.Current_Tier);
            command.Parameters.AddWithValue("@Team", matchStats.Team);
            command.Parameters.AddWithValue("@New_tier", matchStats.New_Tier);
            command.Parameters.AddWithValue("@Won", (object?)matchStats.Won ?? DBNull.Value);
            command.Parameters.AddWithValue("@First_bloods", (object?)matchStats.First_Bloods ?? DBNull.Value);
            command.Parameters.AddWithValue("@First_deaths", (object?)matchStats.First_Deaths ?? DBNull.Value);
            command.Parameters.AddWithValue("@Clutches", (object?)matchStats.Clutches ?? DBNull.Value);
            command.Parameters.AddWithValue("@Party_id", (object?)matchStats.Party_Id ?? DBNull.Value);
            command.Parameters.AddWithValue("@Party_size", (object?)matchStats.Party_Size ?? DBNull.Value);

            command.ExecuteNonQuery();
        }

        public static void UpdateRow(MatchStats matchStats)
        {
            using (SqliteConnection connection = new SqliteConnection(connectionString))
            {
                connection.Open();

                string UpdateRowQuery =
                    @"UPDATE MatchStats
                    SET
                        val_puuid = @Val_puuid,
                        map = @Map,
                        mode = @Mode,
                        rounds = @Rounds,
                        character = @Character,
                        rr_change = @Rr_change,
                        double_kills = @Double_kills,
                        triple_kills = @Triple_kills,
                        quad_kills = @Quad_kills,
                        aces = @Aces,
                        kills = @Kills,
                        knife_kills = @Knife_kills,
                        deaths = @Deaths,
                        knife_deaths = @Knife_deaths,
                        assists = @Assists,
                        bodyshots = @Bodyshots,
                        headshots = @Headshots,
                        score = @Score,
                        damage = @Damage,
                        c_casts = @C_casts,
                        q_casts = @Q_casts,
                        e_casts = @E_casts,
                        x_casts = @X_casts,
                        damage_to_allies = @Damage_to_allies,
                        damage_from_allies = @Damage_from_allies,
                        game_length = @Game_length,
                        game_start_patched = @Game_start_patched,
                        mvp = @MVP,
                        current_tier = @Current_tier,
                        team = @Team,
                        new_tier = @New_tier,
                        won = @Won,
                        first_bloods = @First_bloods,
                        first_deaths = @First_deaths,
                        clutches = @Clutches,
                        party_id = @Party_id,
                        party_size = @Party_size
                    WHERE match_id = @Match_id AND val_puuid = @Val_puuid";

                using (SqliteCommand command = new(UpdateRowQuery, connection))
                {
                    command.Parameters.AddWithValue("@Match_id", matchStats.Match_id);
                    command.Parameters.AddWithValue("@Val_puuid", matchStats.Val_puuid);
                    command.Parameters.AddWithValue("@Map", matchStats.Map);
                    command.Parameters.AddWithValue("@Mode", matchStats.Mode);
                    command.Parameters.AddWithValue("@Rounds", matchStats.Rounds);
                    command.Parameters.AddWithValue("@Character", matchStats.Character);
                    command.Parameters.AddWithValue("@Rr_change", matchStats.Rr_change);
                    command.Parameters.AddWithValue("@Double_kills", matchStats.Double_Kills);
                    command.Parameters.AddWithValue("@Triple_kills", matchStats.Triple_Kills);
                    command.Parameters.AddWithValue("@Quad_kills", matchStats.Quad_Kills);
                    command.Parameters.AddWithValue("@Aces", matchStats.Aces);
                    command.Parameters.AddWithValue("@Kills", matchStats.Kills);
                    command.Parameters.AddWithValue("@Knife_kills", matchStats.Knife_Kills);
                    command.Parameters.AddWithValue("@Deaths", matchStats.Deaths);
                    command.Parameters.AddWithValue("@Knife_deaths", matchStats.Knife_Deaths);
                    command.Parameters.AddWithValue("@Assists", matchStats.Assists);
                    command.Parameters.AddWithValue("@Bodyshots", matchStats.Bodyshots);
                    command.Parameters.AddWithValue("@Headshots", matchStats.Headshots);
                    command.Parameters.AddWithValue("@Score", matchStats.Score);
                    command.Parameters.AddWithValue("@Damage", matchStats.Damage);
                    command.Parameters.AddWithValue("@C_casts", matchStats.C_casts);
                    command.Parameters.AddWithValue("@Q_casts", matchStats.Q_casts);
                    command.Parameters.AddWithValue("@E_casts", matchStats.E_casts);
                    command.Parameters.AddWithValue("@X_casts", matchStats.X_casts);
                    command.Parameters.AddWithValue("@Damage_to_allies", matchStats.Damage_To_Allies);
                    command.Parameters.AddWithValue("@Damage_from_allies", matchStats.Damage_From_Allies);
                    command.Parameters.AddWithValue("@Game_length", matchStats.Game_Length);
                    command.Parameters.AddWithValue("@Game_start_patched", matchStats.Game_Start_Patched);
                    command.Parameters.AddWithValue("@MVP", matchStats.MVP);
                    command.Parameters.AddWithValue("@Current_tier", matchStats.Current_Tier);
                    command.Parameters.AddWithValue("@Team", matchStats.Team);
                    command.Parameters.AddWithValue("@New_tier", matchStats.New_Tier);
                    command.Parameters.AddWithValue("@Won", (object?)matchStats.Won ?? DBNull.Value);
                    command.Parameters.AddWithValue("@First_bloods", (object?)matchStats.First_Bloods ?? DBNull.Value);
                    command.Parameters.AddWithValue("@First_deaths", (object?)matchStats.First_Deaths ?? DBNull.Value);
                    command.Parameters.AddWithValue("@Clutches", (object?)matchStats.Clutches ?? DBNull.Value);
                    command.Parameters.AddWithValue("@Party_id", (object?)matchStats.Party_Id ?? DBNull.Value);
                    command.Parameters.AddWithValue("@Party_size", (object?)matchStats.Party_Size ?? DBNull.Value);

                    command.ExecuteNonQuery();
                }
            }
        }

        public static bool UpdateRrAndTier(string matchId, string puuid, int rrChange, byte newTier)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            const string sql =
                @"UPDATE MatchStats
                SET rr_change = @rrChange,
                    new_tier = @newTier
                WHERE match_id = @matchId
                  AND val_puuid = @puuid;";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@rrChange", rrChange);
            command.Parameters.AddWithValue("@newTier", newTier);
            command.Parameters.AddWithValue("@matchId", matchId);
            command.Parameters.AddWithValue("@puuid", puuid);
            return command.ExecuteNonQuery() > 0;
        }

        public static MatchStats? GetRow(string matchId, string puuid)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            // TODO make sql queries not lock db
            string sql = "SELECT * FROM MatchStats WHERE match_id = @match_id and val_puuid = @val_puuid";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@match_id", matchId);
            command.Parameters.AddWithValue("@val_puuid", puuid);

            using SqliteDataReader reader = command.ExecuteReader();

            if (!reader.Read())
            {
                return null;
            }

            return MatchStats.CreateFromRow(reader);
        }

        public static MatchStats? GetLastCompMatchStats(string puuid)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            // TODO make sql queries not lock db
            string sql = "SELECT * FROM MatchStats WHERE val_puuid = @val_puuid and mode = @mode COLLATE NOCASE AND (new_tier IS NULL OR new_tier != 0 OR COALESCE(current_tier, 0) = 0) ORDER BY game_start_patched DESC LIMIT 1";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@val_puuid", puuid);
            command.Parameters.AddWithValue("@mode", Modes.Competitive.ToDescriptionString());

            using SqliteDataReader reader = command.ExecuteReader();

            if (!reader.Read())
            {
                return null;
            }

            return MatchStats.CreateFromRow(reader);
        }

        // Positive counts are wins; negative counts are losses.
        public static int GetCompetitiveStreak(MatchStats stats, Matches match)
        {
            if (ModesExtension.ModeFromString(match.Mode.Safe()) != Modes.Competitive || match.Game_Start is not long start)
                return 0;
            bool? result = StreakResult(stats.Won, stats.Team, match.Blue_Team_Rounds_Won, match.Red_Team_Rounds_Won, match.Blue_Team_Win);
            if (!result.HasValue) return 0;

            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteCommand command = new(@"SELECT ms.won, ms.team, m.blue_team_rounds_won, m.red_team_rounds_won, m.blue_team_win
                FROM MatchStats ms JOIN Matches m ON m.match_id = ms.match_id
                WHERE ms.val_puuid = @puuid AND ms.mode = @mode COLLATE NOCASE AND m.game_start < @start
                ORDER BY m.game_start DESC", connection);
            command.Parameters.AddWithValue("@puuid", stats.Val_puuid);
            command.Parameters.AddWithValue("@mode", Modes.Competitive.ToDescriptionString());
            command.Parameters.AddWithValue("@start", start);
            using SqliteDataReader reader = command.ExecuteReader();
            int count = 1;
            while (reader.Read())
            {
                bool? previous = StreakResult(reader.IsDBNull(0) ? null : reader.GetBoolean(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetByte(2), reader.IsDBNull(3) ? null : reader.GetByte(3),
                    reader.IsDBNull(4) ? null : reader.GetBoolean(4));
                if (previous != result) break;
                count++;
            }
            return result.Value ? count : -count;
        }

        internal static bool? StreakResult(bool? won, string? team, byte? blue, byte? red, bool? blueWin)
        {
            if (won.HasValue) return won;
            // Missing team data is stored as 0-0 rounds by MatchesExtension.CreateFromJson.
            if (!blue.HasValue || !red.HasValue || blue == red || !blueWin.HasValue) return null;
            if (string.Equals(team, "blue", StringComparison.OrdinalIgnoreCase)) return blueWin;
            if (string.Equals(team, "red", StringComparison.OrdinalIgnoreCase)) return !blueWin.Value;
            return null;
        }

        public static List<string> GetNewerCompMatchIds(string puuid, long gameStart)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteCommand command = new(@"SELECT ms.match_id FROM MatchStats ms
                JOIN Matches m ON ms.match_id = m.match_id
                WHERE ms.val_puuid = @puuid AND ms.mode = @mode COLLATE NOCASE AND m.game_start > @game_start", connection);
            command.Parameters.AddWithValue("@puuid", puuid);
            command.Parameters.AddWithValue("@mode", Modes.Competitive.ToDescriptionString());
            command.Parameters.AddWithValue("@game_start", gameStart);
            using SqliteDataReader reader = command.ExecuteReader();
            List<string> ids = [];
            while (reader.Read()) ids.Add(reader.GetString(0));
            return ids;
        }

        public static List<MatchStats> GetLast10Competitive(string puuid) => GetRecentCompetitive(puuid, 10);

        public static List<MatchStats> GetRecentCompetitive(string puuid, int count)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteCommand command = new(@"SELECT ms.*, m.blue_team_rounds_won, m.red_team_rounds_won, m.blue_team_win FROM MatchStats ms
                JOIN Matches m ON ms.match_id = m.match_id
                WHERE ms.val_puuid = @puuid AND ms.mode = @mode COLLATE NOCASE
                ORDER BY m.game_start DESC LIMIT @count", connection);
            command.Parameters.AddWithValue("@puuid", puuid);
            command.Parameters.AddWithValue("@mode", Modes.Competitive.ToDescriptionString());
            command.Parameters.AddWithValue("@count", count);
            using SqliteDataReader reader = command.ExecuteReader();
            List<MatchStats> matches = [];
            while (reader.Read())
            {
                MatchStats stats = MatchStats.CreateFromRow(reader);
                int blue = reader.GetOrdinal("blue_team_rounds_won");
                int red = reader.GetOrdinal("red_team_rounds_won");
                int blueWin = reader.GetOrdinal("blue_team_win");
                stats.Won = StreakResult(stats.Won, stats.Team,
                    reader.IsDBNull(blue) ? null : reader.GetByte(blue),
                    reader.IsDBNull(red) ? null : reader.GetByte(red),
                    reader.IsDBNull(blueWin) ? null : reader.GetBoolean(blueWin));
                matches.Add(stats);
            }
            return matches;
        }

        public static DateTime? GetEarliestCompetitivePartyDate()
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteCommand command = new(@"SELECT MIN(m.game_start_patched_utc) FROM MatchStats ms
                JOIN Matches m ON ms.match_id = m.match_id
                WHERE ms.mode = @mode COLLATE NOCASE AND ms.party_id IS NOT NULL AND ms.party_size IS NOT NULL", connection);
            command.Parameters.AddWithValue("@mode", Modes.Competitive.ToDescriptionString());
            object? value = command.ExecuteScalar();
            return value == null || value == DBNull.Value ? null : DateTime.SpecifyKind(Convert.ToDateTime(value, CultureInfo.InvariantCulture), DateTimeKind.Utc);
        }

        public static IEnumerable<MatchStats> GetCompMatchStats(string puuid, DateTime startDateUTC, DateTime endDateUTC)
        {
            List<MatchStats> matches = [];

            using SqliteConnection connection = new(connectionString);
            connection.Open();

            string sql =
                @"SELECT ms.*
                FROM MatchStats ms
                JOIN Matches m ON ms.match_id = m.match_id
                WHERE ms.val_puuid = @val_puuid
                AND ms.mode = @mode COLLATE NOCASE
                AND m.game_start_patched_utc >= @start_date
                AND m.game_start_patched_utc <= @end_date
                ORDER BY m.game_start_patched_utc DESC;
                ";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@val_puuid", puuid);
            command.Parameters.AddWithValue("@mode", Modes.Competitive.ToDescriptionString());
            command.Parameters.AddWithValue("@start_date", startDateUTC);
            command.Parameters.AddWithValue("@end_date", endDateUTC);

            using SqliteDataReader reader = command.ExecuteReader();

            while (reader.Read())
            {
                matches.Add(MatchStats.CreateFromRow(reader));
            }

            return matches;
        }

        public static IEnumerable<MatchStats> GetAllMatchStats(string puuid, DateTime startDateUTC, DateTime endDateUTC)
        {
            List<MatchStats> matches = [];

            using SqliteConnection connection = new(connectionString);
            connection.Open();

            string sql =
                @"SELECT ms.*
                FROM MatchStats ms
                JOIN Matches m ON ms.match_id = m.match_id
                WHERE ms.val_puuid = @val_puuid
                AND m.game_start_patched_utc >= @start_date
                AND m.game_start_patched_utc <= @end_date
                ORDER BY m.game_start_patched_utc DESC;
                ";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@val_puuid", puuid);
            command.Parameters.AddWithValue("@start_date", startDateUTC);
            command.Parameters.AddWithValue("@end_date", endDateUTC);

            using SqliteDataReader reader = command.ExecuteReader();

            while (reader.Read())
            {
                matches.Add(MatchStats.CreateFromRow(reader));
            }

            return matches;
        }

        public static OverallMatchStats? GetSumOfMatchStats(string valPuuid, Maps? map, Agents? agent, Modes? mode, DateTime? fromDate, DateTime? toDate)
        {
            using SqliteConnection connection = new SqliteConnection(connectionString);
            connection.Open();

            string UpdateRowQuery =
                @"SELECT 
                    val_puuid,
		            SUM(rounds) as sum_of_rounds,
                    SUM(rr_change) as sum_of_rr_change,
                    SUM(double_kills) as sum_of_double_kills,
                    SUM(triple_kills) as sum_of_triple_kills,
                    SUM(quad_kills) as sum_of_quad_kills,
                    SUM(aces) as sum_of_aces,
                    SUM(kills) as sum_of_kills,
                    SUM(knife_kills) as sum_of_knife_kills,
                    SUM(deaths) as sum_of_deaths,
                    SUM(knife_deaths) as sum_of_knife_deaths,
                    SUM(assists) as sum_of_assists,
                    AVG(bodyshots) as sum_of_bodyshots,
                    AVG(headshots) as sum_of_headshots,
                    SUM(score) as sum_of_score,
                    SUM(damage) as sum_of_damage,
                    SUM(c_casts) as sum_of_c_casts,
                    SUM(q_casts) as sum_of_q_casts,
                    SUM(e_casts) as sum_of_e_casts,
                    SUM(x_casts) as sum_of_x_casts,
                    SUM(damage_to_allies) as sum_of_damage_to_allies,
                    SUM(damage_from_allies) as sum_of_damage_from_allies,
                    SUM(game_length) as sum_of_game_length,
                    SUM(mvp) as sum_of_mvp
	            FROM 
		            MatchStats 
	            WHERE 
		            val_puuid = @val_puuid
		            AND (@map IS NULL OR map = @map)
		            AND (@character IS NULL OR character = @character)
		            AND (@mode IS NULL OR mode = @mode)
		            AND (@from_date IS NULL OR game_start_patched >= @from_date)
		            AND (@to_date IS NULL OR game_start_patched <= @to_date)";

            using SqliteCommand command = new(UpdateRowQuery, connection);
            command.Parameters.AddWithValue("@val_puuid", valPuuid);
            command.Parameters.AddWithValue("@map", map == null ? DBNull.Value : map.ToDescriptionString());
            command.Parameters.AddWithValue("@character", agent == null ? DBNull.Value : agent.ToDescriptionString());
            command.Parameters.AddWithValue("@mode", mode == null ? DBNull.Value : mode.ToDescriptionString());
            command.Parameters.AddWithValue("@from_date", fromDate == null ? DBNull.Value : fromDate);
            command.Parameters.AddWithValue("@to_date", toDate == null ? DBNull.Value : toDate);

            using SqliteDataReader reader = command.ExecuteReader();

            if (!reader.Read())
            {
                return null;
            }

            return OverallMatchStats.CreateFromRow(reader);
        }

        // Shouldn't really be used.. just for testing
        public static bool DeleteMatch(string matchId)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            string sql = "DELETE FROM MatchStats WHERE match_id LIKE @matchid;";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@matchid", matchId);

            return command.ExecuteNonQuery() > 0;
        }

        public static bool MatchIdExistsForUser(string matchId, string puuid)
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            string sql = "SELECT * FROM MatchStats WHERE val_puuid = @val_puuid AND match_id = @match_id";

            using SqliteCommand command = new(sql, connection);
            command.Parameters.AddWithValue("@val_puuid", puuid);
            command.Parameters.AddWithValue("@match_id", matchId);

            using SqliteDataReader reader = command.ExecuteReader();
            return reader.Read();
        }

        public static int MatchTotalCount()
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();

            string sql = "SELECT COUNT(*) FROM MatchStats";

            using SqliteCommand command = new(sql, connection);

            return Convert.ToInt32(command.ExecuteScalar());
        }

        public static MatchStats? CreateFromJson(MatchJson? match, MmrHistoryJson? mmr, string puuid)
        {
            if (match == null
                || match.Players == null
                || match.Players.All_Players == null
                || match.Metadata?.MatchId == null
                )
            {
                return null;
            }

            MatchPlayerJson? player = match.Players.All_Players.FirstOrDefault(x => x.Puuid == puuid);
            if (player == null)
            {
                return null;
            }

            MatchMetadataJson? metadata = match.Metadata;
            PlayerAbilityCastsJson? abilities = player.Ability_Casts;

            DateTime? gameStartPatched = null;
            if (!string.IsNullOrEmpty(metadata.Game_Start_Patched) && DateTime.TryParse(metadata.Game_Start_Patched, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime parsedStartPatched))
            {
                gameStartPatched = parsedStartPatched;
            }

            PlayerStatsJson? stats = player.Stats;

            double totalshots = stats == null ? 0 : stats.Headshots + stats.Bodyshots + stats.Legshots;
            double headshot = stats == null || totalshots == 0 ? 0 : stats.Headshots / totalshots * 100.0;
            double bodyshot = stats == null || totalshots == 0 ? 0 : stats.Bodyshots / totalshots * 100.0;

            int score = stats?.Score ?? 0;
            bool mvp = true;
            foreach (MatchPlayerJson mvpPlayer in match.Players.All_Players)
            {
                if (mvpPlayer == null)
                {
                    continue;
                }
                if ((mvpPlayer.Stats?.Score ?? 0) > score)
                {
                    mvp = false;
                }
            }

            byte doubleKills = 0;
            byte tripleKills = 0;
            byte quadKills = 0;
            byte aces = 0;
            byte knifeKills = 0;
            byte knifeDeaths = 0;
            short damageToAllies = 0;
            short damageFromAllies = 0;
            uint gameLength = (uint)metadata.Game_Length;

            // TODO: this is inefficient
            foreach (MatchRoundsJson round in match.Rounds ?? Array.Empty<MatchRoundsJson>())
            {
                MatchRoundPlayerStatsJson? playerRoundStats = round.Player_Stats?.FirstOrDefault(x => x.Player_Puuid == puuid);
                if (playerRoundStats == null)
                {
                    continue;
                }

                int kills = 0;
                if (playerRoundStats.Kill_Events == null)
                {
                    continue;
                }

                for (int i = 0; i < playerRoundStats.Kill_Events.Length; i++)
                {
                    RoundKillEventsJson killEvents = playerRoundStats.Kill_Events[i];
                    if (killEvents.Victim_Puuid != puuid && killEvents.Killer_Team != killEvents.Victim_Team)
                    {
                        kills++;
                    }
                }

                switch (kills)
                {
                    case 2:
                        doubleKills++;
                        continue;
                    case 3:
                        tripleKills++;
                        continue;
                    case 4:
                        quadKills++;
                        continue;
                    case >= 5:
                        aces++;
                        continue;
                    default:
                        continue;
                }

                //foreach (var killEvents in playerRoundStats.Kill_Events)
                //{
                //    if (string.Equals(killEvents.Damage_Weapon_Id, "knife", StringComparison.OrdinalIgnoreCase))
                //    {
                //        knifeKills++;
                //    }
                //  // and add damage from / to allies
                //}
            }

            byte? firstBloods = null;
            byte? firstDeaths = null;
            if (ModesExtension.ModeFromString(metadata.Mode.Safe()) != Modes.Deathmatch)
            {
                foreach (MatchRoundsJson round in match.Rounds ?? Array.Empty<MatchRoundsJson>())
                {
                    var first = (round.Player_Stats ?? Array.Empty<MatchRoundPlayerStatsJson>())
                        .Where(p => p != null)
                        .SelectMany(p => p.Kill_Events ?? Array.Empty<RoundKillEventsJson>())
                        .Where(k => k != null && k.Kill_Time_In_Round.HasValue && k.Killer_Puuid != k.Victim_Puuid && k.Killer_Team != k.Victim_Team)
                        .OrderBy(k => k.Kill_Time_In_Round)
                        .FirstOrDefault();
                    if (first == null) continue;
                    firstBloods ??= 0;
                    firstDeaths ??= 0;
                    if (first.Killer_Puuid == puuid) firstBloods++;
                    if (first.Victim_Puuid == puuid) firstDeaths++;
                }
            }

            bool? won = null;
            if (ModesExtension.ModeFromString(metadata.Mode.Safe()) != Modes.Deathmatch)
            {
                bool blue = string.Equals(player.Team, "blue", StringComparison.OrdinalIgnoreCase);
                bool red = string.Equals(player.Team, "red", StringComparison.OrdinalIgnoreCase);
                if (blue || red)
                {
                    MatchTeamJson? ownTeam = blue ? match.Teams?.Blue : match.Teams?.Red;
                    MatchTeamJson? opposingTeam = blue ? match.Teams?.Red : match.Teams?.Blue;
                    if (ownTeam?.Has_Won == true) won = true;
                    else if (opposingTeam?.Has_Won == true) won = false;
                }
            }

            string? partyId = string.IsNullOrWhiteSpace(player.Party_Id) ? null : player.Party_Id;
            int? partySize = partyId == null || match.Players.All_Players.Any(p => p == null || string.IsNullOrWhiteSpace(p.Party_Id))
                ? null : match.Players.All_Players.Count(p => p.Party_Id == partyId);

            return new MatchStats(
                metadata.MatchId, puuid, metadata.Map.Safe(), metadata.Mode.Safe(), (byte)metadata.Rounds_Played, player.Character.Safe(), mmr?.Mmr_change_to_last_game ?? 0, doubleKills, tripleKills, quadKills, aces
                , (byte)(stats?.Kills ?? 0), knifeKills, (byte)(stats?.Deaths ?? 0), knifeDeaths, (byte)(stats?.Assists ?? 0), bodyshot, headshot, (short)score
                , (short)player.Damage_Made, (byte)(abilities?.C_Cast ?? 0), (byte)(abilities?.Q_Cast ?? 0), (byte)(abilities?.E_Cast ?? 0), (byte)(abilities?.X_Cast ?? 0), damageToAllies, damageFromAllies, gameLength
                , gameStartPatched, mvp, (byte?)player.CurrentTier, player.Team, (byte)(mmr?.Currenttier ?? 0), won, firstBloods, firstDeaths, CountClutches(match, player, puuid), partyId, partySize
                );
        }

        private static int? CountClutches(MatchJson match, MatchPlayerJson player, string puuid)
        {
            var mode = ModesExtension.ModeFromString(match.Metadata?.Mode.Safe() ?? "");
            if (mode is Modes.Deathmatch or Modes.TeamDeathmatch or Modes.Escalation or Modes.SnowBallFight)
                return null;

            int? count = null;
            foreach (var round in match.Rounds ?? [])
            {
                var allKills = (round.Player_Stats ?? []).Where(p => p != null)
                    .SelectMany(p => p.Kill_Events ?? []).Where(k => k != null).ToList();
                if (!allKills.Any(k => k.Player_Locations_On_kill is { Length: > 0 })) continue;
                count ??= 0;
                if (string.IsNullOrEmpty(player.Team) || !string.Equals(round.Winning_Team, player.Team, StringComparison.OrdinalIgnoreCase)) continue;

                long cutoff = long.MaxValue;
                if (round.Bomb_Planted == true && round.Plant_Events?.Plant_Time_In_Round is int plant) cutoff = (long)plant + 45000;
                else if (round.Bomb_Planted != true && string.Equals(round.End_Type, "Round timer expired", StringComparison.OrdinalIgnoreCase)) cutoff = 100000;
                if (round.Bomb_Defused == true && round.Defuse_Events?.Defuse_Time_In_Round is int defuse) cutoff = Math.Min(cutoff, defuse);
                var kills = allKills.Where(k => k.Kill_Time_In_Round.HasValue && k.Kill_Time_In_Round.Value <= cutoff)
                    .OrderBy(k => k.Kill_Time_In_Round).ToList();
                var victims = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < kills.Count; i++)
                {
                    var kill = kills[i];
                    if (!string.IsNullOrEmpty(kill.Victim_Puuid)) victims.Add(kill.Victim_Puuid);
                    var locations = kill.Player_Locations_On_kill ?? [];
                    if (!locations.Any(p => string.Equals(p.Player_Puuid, puuid, StringComparison.OrdinalIgnoreCase))) continue;
                    bool teammate = locations.Any(p => !string.Equals(p.Player_Puuid, puuid, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(p.Player_Team, player.Team, StringComparison.OrdinalIgnoreCase));
                    if (!teammate)
                        teammate = kills.Skip(i + 1).Any(k =>
                            (!string.IsNullOrEmpty(k.Victim_Puuid) && !victims.Contains(k.Victim_Puuid)
                                && !string.Equals(k.Victim_Puuid, puuid, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(k.Victim_Team, player.Team, StringComparison.OrdinalIgnoreCase))
                            || (k.Player_Locations_On_kill ?? []).Any(p => !string.IsNullOrEmpty(p.Player_Puuid)
                                && !victims.Contains(p.Player_Puuid) && !string.Equals(p.Player_Puuid, puuid, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(p.Player_Team, player.Team, StringComparison.OrdinalIgnoreCase)));
                    if (!teammate && locations.Count(p => !string.IsNullOrEmpty(p.Player_Team)
                        && !string.Equals(p.Player_Team, player.Team, StringComparison.OrdinalIgnoreCase)) >= 2)
                    {
                        count++;
                        break;
                    }
                }
            }
            return count;
        }
    }
}
