using System.Globalization;
using System.Text;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.GenericExtensions;
using ValorantApp.Valorant;
using ValorantApp.Valorant.Enums;
using ValorantApp.Valorant.Helpers;

namespace ValorantApp.DiscordBot
{
    public readonly record struct StatsEmbedData(string Title, string Description);
    public readonly record struct StatsCommandResult(bool Success, string? ErrorMessage, StatsEmbedData? Data)
    {
        public static StatsCommandResult Error(string message) => new(false, message, null);
        public static StatsCommandResult Ok(StatsEmbedData data) => new(true, null, data);
    }

    public class StatsCommandService(BaseValorantProgram program, TimeProvider clock)
    {
        public StatsCommandResult GetPlayedWith((ulong Id, string Name) caller, (ulong Id, string Name) target, ulong channelId)
        {
            if (caller.Id == target.Id)
                return StatsCommandResult.Error("You cannot use this command with yourself.");

            List<BaseValorantUser> users = [];
            foreach (var player in new[] { caller, target })
            {
                ValorantUsers? row = ValorantUsersExtension.GetRowDiscordId(player.Id);
                BaseValorantUser? user = row == null ? null : program.GetValorantUser(row.Val_puuid);
                if (user == null)
                    return StatsCommandResult.Error($"Discord user {player.Name} is not linked to a Valorant account.");
                if (!user.IsInChannel(channelId))
                    return StatsCommandResult.Error($"Valorant user {player.Name} must be connected to this channel to use this command.");
                users.Add(user);
            }

            DateTime now = clock.GetUtcNow().UtcDateTime;
            var games = users.SelectMany(user => user.GetBaseValorantMatch(now.AddMonths(-2), now, false))
                .Where(match => ModesExtension.ModeFromString(match.Matches.Mode.Safe()) != Modes.Deathmatch)
                .Where(match => !string.IsNullOrEmpty(match.MatchStats.Team))
                .GroupBy(match => (match.MatchStats.Match_id, Team: match.MatchStats.Team!.ToUpperInvariant()))
                .Where(group => group.Select(match => match.MatchStats.Val_puuid).Distinct().Count() == 2)
                .ToList();
            if (games.Count == 0)
                return StatsCommandResult.Error("No shared games on the same team in the last two months.");

            var results = games.Select(group => group.Select(match => MatchStatsExtension.StreakResult(
                match.MatchStats.Won, match.MatchStats.Team, match.Matches.Blue_Team_Rounds_Won,
                match.Matches.Red_Team_Rounds_Won, match.Matches.Blue_Team_Win)).FirstOrDefault(result => result.HasValue)).ToList();
            int wins = results.Count(result => result == true);
            int losses = results.Count(result => result == false);
            int unknown = results.Count(result => !result.HasValue);
            string names = string.Join(", ", users.Select(user => $"{user.UserInfo.Val_username}#{user.UserInfo.Val_tagname}"));
            string description = $"{names}\nShared games on the same team in the last two months (all modes except Deathmatch)\nGames: {games.Count} | Wins: {wins} | Losses: {losses}";
            if (unknown > 0) description += $" | Draws/unknown: {unknown}";
            return StatsCommandResult.Ok(new StatsEmbedData("Played together", description));
        }

        public StatsCommandResult GetStack(IReadOnlyList<(ulong Id, string Name)> players, ulong channelId)
        {
            if (players.Select(p => p.Id).Distinct().Count() != players.Count)
                return StatsCommandResult.Error("The same Discord user cannot be given twice.");

            List<BaseValorantUser> users = [];
            foreach (var player in players)
            {
                ValorantUsers? row = ValorantUsersExtension.GetRowDiscordId(player.Id);
                BaseValorantUser? user = row == null ? null : program.GetValorantUser(row.Val_puuid);
                if (user == null)
                    return StatsCommandResult.Error($"Could not find Valorant User for Discord User {player.Name}");
                if (!user.IsInChannel(channelId))
                    return StatsCommandResult.Error($"Valorant user {player.Name} must be connected to this channel to use this command.");
                users.Add(user);
            }

            DateTime now = clock.GetUtcNow().UtcDateTime;
            var games = users.SelectMany(user => user.GetBaseValorantMatch(now.AddMonths(-2), now, true))
                .Where(match => !string.IsNullOrEmpty(match.MatchStats.Team))
                .GroupBy(match => (match.MatchStats.Match_id, Team: match.MatchStats.Team!.ToUpperInvariant()))
                .Where(group => group.Select(match => match.MatchStats.Val_puuid).Distinct().Count() == 5)
                .ToList();
            if (games.Count == 0)
                return StatsCommandResult.Error("No shared competitive games for these five players in the last two months.");

            int wins = games.Count(group => group.Select(match => MatchStatsExtension.StreakResult(
                match.MatchStats.Won, match.MatchStats.Team, match.Matches.Blue_Team_Rounds_Won,
                match.Matches.Red_Team_Rounds_Won, match.Matches.Blue_Team_Win)).FirstOrDefault(result => result.HasValue) == true);
            string names = string.Join(", ", users.Select(user => $"{user.UserInfo.Val_username}#{user.UserInfo.Val_tagname}"));
            string rate = (100.0 * wins / games.Count).ToString("0.00", CultureInfo.InvariantCulture);
            return StatsCommandResult.Ok(new StatsEmbedData("Five-stack competitive win rate", $"{names}\nGames: {games.Count} | Wins: {wins} | Win rate: {rate}%"));
        }

        public StatsCommandResult GetParty(IReadOnlyList<(ulong Id, string Name)> players, ulong channelId)
        {
            if (players.Count is < 2 or > 3)
                return StatsCommandResult.Error("Choose two or three players.");
            if (players.Select(p => p.Id).Distinct().Count() != players.Count)
                return StatsCommandResult.Error("The same Discord user cannot be given twice.");

            List<BaseValorantUser> users = [];
            foreach (var player in players)
            {
                ValorantUsers? row = ValorantUsersExtension.GetRowDiscordId(player.Id);
                BaseValorantUser? user = row == null ? null : program.GetValorantUser(row.Val_puuid);
                if (user == null)
                    return StatsCommandResult.Error($"Could not find Valorant User for Discord User {player.Name}");
                if (!user.IsInChannel(channelId))
                    return StatsCommandResult.Error($"Valorant user {player.Name} must be connected to this channel to use this command.");
                users.Add(user);
            }

            DateTime now = clock.GetUtcNow().UtcDateTime;
            DateTime start = now.AddMonths(-2);
            DateTime? earliest = MatchStatsExtension.GetEarliestCompetitivePartyDate();
            string since = earliest.HasValue
                ? $"Games counted since {(earliest.Value > start ? earliest.Value : start):yyyy-MM-dd} UTC."
                : "No stored competitive matches have party data yet.";
            var games = users.SelectMany(user => user.GetBaseValorantMatch(start, now, true))
                .Where(match => !string.IsNullOrWhiteSpace(match.MatchStats.Party_Id) && match.MatchStats.Party_Size == players.Count)
                .GroupBy(match => (match.MatchStats.Match_id, match.MatchStats.Party_Id))
                .Where(group => group.Select(match => match.MatchStats.Val_puuid).Distinct().Count() == players.Count)
                .ToList();
            if (games.Count == 0)
                return StatsCommandResult.Error($"No shared competitive games for this exact party in the last two months.\n{since}");

            int wins = games.Count(group => group.Select(match => MatchStatsExtension.StreakResult(
                match.MatchStats.Won, match.MatchStats.Team, match.Matches.Blue_Team_Rounds_Won,
                match.Matches.Red_Team_Rounds_Won, match.Matches.Blue_Team_Win)).FirstOrDefault(result => result.HasValue) == true);
            string names = string.Join(", ", users.Select(user => $"{user.UserInfo.Val_username}#{user.UserInfo.Val_tagname}"));
            string rate = (100.0 * wins / games.Count).ToString("0.00", CultureInfo.InvariantCulture);
            return StatsCommandResult.Ok(new StatsEmbedData("Party competitive win rate", $"{names}\nGames: {games.Count} | Wins: {wins} | Win rate: {rate}%\n{since}"));
        }

        public StatsCommandResult GetDuos(ulong channelId)
        {
            var users = ValorantUsersExtension.GetAllRows()
                .Where(row => row.Expires_at == null || row.Is_active)
                .Select(row => (Row: row, User: program.GetValorantUser(row.Val_puuid)))
                .Where(entry => entry.User != null && entry.User.IsInChannel(channelId))
                .OrderBy(entry => $"{entry.Row.Val_username}#{entry.Row.Val_tagname}", StringComparer.Ordinal)
                .ThenBy(entry => entry.Row.Val_puuid, StringComparer.Ordinal)
                .ToList();
            if (users.Count < 2)
                return StatsCommandResult.Error("At least two tracked players must be connected to this channel.");

            DateTime now = clock.GetUtcNow().UtcDateTime;
            var matches = users.Select(entry => entry.User!.GetBaseValorantMatch(now.AddMonths(-2), now, true)
                .Where(match => !string.IsNullOrEmpty(match.MatchStats.Team)).ToList()).ToList();
            var keys = matches.Select(list => list.Select(match => (match.MatchStats.Match_id, Team: match.MatchStats.Team!.ToUpperInvariant())).ToHashSet()).ToList();
            var wins = matches.SelectMany(list => list)
                .GroupBy(match => (match.MatchStats.Match_id, Team: match.MatchStats.Team!.ToUpperInvariant()))
                .ToDictionary(group => group.Key, group => group.Select(match => MatchStatsExtension.StreakResult(
                    match.MatchStats.Won, match.MatchStats.Team, match.Matches.Blue_Team_Rounds_Won,
                    match.Matches.Red_Team_Rounds_Won, match.Matches.Blue_Team_Win)).FirstOrDefault(result => result.HasValue) == true);

            var pairs = new List<(string First, string Second, int Games, double Together, double? FirstApart, double? SecondApart, double? Score)>();
            int tooFew = 0;
            for (int i = 0; i < users.Count; i++)
            for (int j = i + 1; j < users.Count; j++)
            {
                var together = keys[i].Intersect(keys[j]).ToHashSet();
                if (together.Count < 5)
                {
                    if (together.Count > 0) tooFew++;
                    continue;
                }
                var firstApart = keys[i].Except(together).ToList();
                var secondApart = keys[j].Except(together).ToList();
                double togetherRate = 100.0 * together.Count(key => wins[key]) / together.Count;
                double? firstRate = firstApart.Count == 0 ? null : 100.0 * firstApart.Count(key => wins[key]) / firstApart.Count;
                double? secondRate = secondApart.Count == 0 ? null : 100.0 * secondApart.Count(key => wins[key]) / secondApart.Count;
                double? average = firstRate.HasValue && secondRate.HasValue ? (firstRate.Value + secondRate.Value) / 2 : firstRate ?? secondRate;
                pairs.Add(($"{users[i].Row.Val_username}#{users[i].Row.Val_tagname}", $"{users[j].Row.Val_username}#{users[j].Row.Val_tagname}",
                    together.Count, togetherRate, firstRate, secondRate, average.HasValue ? togetherRate - average.Value : null));
            }
            if (pairs.Count == 0)
                return StatsCommandResult.Error("No qualifying pair: a pair needs 5 games together in the last two months.");

            static string Rate(double? value) => value.HasValue ? value.Value.ToString("0.00", CultureInfo.InvariantCulture) + "%" : "N/A";
            var description = new StringBuilder();
            foreach (var pair in pairs.OrderByDescending(pair => pair.Score.HasValue).ThenByDescending(pair => pair.Score)
                .ThenByDescending(pair => pair.Games).ThenBy(pair => pair.First, StringComparer.Ordinal)
                .ThenBy(pair => pair.Second, StringComparer.Ordinal).Take(10))
                description.AppendLine($"**{pair.First} & {pair.Second}**\nTogether: {pair.Games} games | {Rate(pair.Together)} wins\nApart: {pair.First} {Rate(pair.FirstApart)} | {pair.Second} {Rate(pair.SecondApart)}");
            if (tooFew > 0) description.AppendLine(tooFew == 1
                ? "1 other pair has too few games together (under 5)."
                : $"{tooFew} other pairs have too few games together (under 5).");
            return StatsCommandResult.Ok(new StatsEmbedData("Duo competitive win rates", description.ToString().TrimEnd()));
        }

        public StatsCommandResult GetStats(ulong discordUserId, string discordUsername, ulong channelId, string? act = null)
        {
            ValorantUsers? row = ValorantUsersExtension.GetRowDiscordId(discordUserId);
            BaseValorantUser? user = row == null ? null : program.GetValorantUser(row.Val_puuid);
            if (user == null)
                return StatsCommandResult.Error($"Could not find Valorant User for Discord User {discordUsername}");
            if (!user.IsInChannel(channelId))
                return StatsCommandResult.Error("Valorant user must be connected to this channel to use this command.");

            EpisodeActInfos? season = act == null
                ? EpisodeActExtension.GetEpisodeActInfosForDate(clock.GetUtcNow().UtcDateTime)
                : EpisodeActExtension.GetEpisodeActInfo(act.Trim().ToUpperInvariant());
            if (season == null)
                return StatsCommandResult.Error(act == null
                    ? "No act covers today. Specify an act, for example E26A6."
                    : "Unknown act. Use a format such as E26A6.");

            List<BaseValorantMatch> matches = user.GetBaseValorantMatchBySeason(season)
                .Where(m => m.Matches.Game_Start_Patched_UTC < season.EndDate).ToList();
            if (matches.Count == 0)
                return StatsCommandResult.Error($"No stored competitive matches for E{season.Episode}A{season.Act}.");

            static bool Won(BaseValorantMatch m) => MatchStatsExtension.StreakResult(m.MatchStats.Won, m.MatchStats.Team,
                m.Matches.Blue_Team_Rounds_Won, m.Matches.Red_Team_Rounds_Won, m.Matches.Blue_Team_Win) == true;
            static string F(double number) => number.ToString("0.00", CultureInfo.InvariantCulture);
            int games = matches.Count;
            int wins = matches.Count(Won);
            var scored = matches.Where(m => m.Matches.Rounds_Played > 0).ToList();
            double rounds = scored.Sum(m => (double)m.Matches.Rounds_Played!.Value);
            double? averageRounds = matches.Average(m => (double?)m.Matches.Rounds_Played);
            StringBuilder description = new();
            description.AppendLine($"Games: {games} | Wins: {wins} | Win rate: {F(100.0 * wins / games)}%");
            description.AppendLine($"Headshots: {F(matches.Average(m => m.MatchStats.Headshots))}% | Combat score: {(rounds == 0 ? "N/A" : F(scored.Sum(m => (double)m.MatchStats.Score) / rounds))}");
            description.AppendLine($"Triple kills: {F(matches.Average(m => m.MatchStats.Triple_Kills))} | Quad kills: {F(matches.Average(m => m.MatchStats.Quad_Kills))} | Aces: {F(matches.Average(m => m.MatchStats.Aces))} per game");
            double? firstBloods = matches.Average(m => (double?)m.MatchStats.First_Bloods);
            double? firstDeaths = matches.Average(m => (double?)m.MatchStats.First_Deaths);
            description.AppendLine($"First bloods: {(firstBloods.HasValue ? F(firstBloods.Value) : "N/A")} | First deaths: {(firstDeaths.HasValue ? F(firstDeaths.Value) : "N/A")} per game");
            double? clutches = matches.Average(m => (double?)m.MatchStats.Clutches);
            description.AppendLine($"Clutches: {(clutches.HasValue ? F(clutches.Value) : "N/A")} per game");
            description.AppendLine($"Average game length: {F(matches.Average(m => (double)m.Matches.Game_Length) / 60)} min | Rounds: {(averageRounds.HasValue ? F(averageRounds.Value) : "N/A")}");
            description.AppendLine("\n**Maps** (games | wins | win rate)");
            foreach (var map in matches.GroupBy(m => m.Matches.Map ?? "Unknown").OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
            {
                string line = $"{map.Key}: {map.Count()} | {map.Count(Won)} | {F(100.0 * map.Count(Won) / map.Count())}%\n";
                description.Append(line);
            }
            return StatsCommandResult.Ok(new StatsEmbedData($"Competitive stats — E{season.Episode}A{season.Act}", description.ToString()));
        }
    }
}
