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
