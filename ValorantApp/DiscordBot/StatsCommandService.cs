using System.Globalization;
using System.Text;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.Valorant;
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
            description.AppendLine($"Average K/D/A: {F(matches.Average(m => m.MatchStats.Kills))} / {F(matches.Average(m => m.MatchStats.Deaths))} / {F(matches.Average(m => m.MatchStats.Assists))}");
            description.AppendLine($"Headshots: {F(matches.Average(m => m.MatchStats.Headshots))}% | Combat score: {(rounds == 0 ? "N/A" : F(scored.Sum(m => (double)m.MatchStats.Score) / rounds))}");
            description.AppendLine($"Triple kills: {F(matches.Average(m => m.MatchStats.Triple_Kills))} | Quad kills: {F(matches.Average(m => m.MatchStats.Quad_Kills))} | Aces: {F(matches.Average(m => m.MatchStats.Aces))} per game");
            description.AppendLine($"Average game length: {F(matches.Average(m => (double)m.Matches.Game_Length) / 60)} min | Rounds: {(averageRounds.HasValue ? F(averageRounds.Value) : "N/A")}");
            description.AppendLine("\n**Maps** (games | wins | win rate)");
            foreach (var map in matches.GroupBy(m => m.Matches.Map ?? "Unknown").OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
            {
                string line = $"{map.Key}: {map.Count()} | {map.Count(Won)} | {F(100.0 * map.Count(Won) / map.Count())}%\n";
                if (description.Length + line.Length > 4070)
                {
                    description.AppendLine("Additional maps omitted.");
                    break;
                }
                description.Append(line);
            }
            return StatsCommandResult.Ok(new StatsEmbedData($"Competitive stats — E{season.Episode}A{season.Act}", description.ToString()));
        }
    }
}
