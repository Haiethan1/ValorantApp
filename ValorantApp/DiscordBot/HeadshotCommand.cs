using System.Globalization;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;

namespace ValorantApp.DiscordBot
{
    public static class HeadshotCommand
    {
        public static CommandResult Get(ulong discordUserId, int days, DateTime nowUtc)
        {
            days = Math.Clamp(days, 1, 365);
            ValorantUsers? user = ValorantUsersExtension.GetRowDiscordId(discordUserId);
            if (user == null)
            {
                return CommandResult.Error("No Valorant account is linked to you. Use /addme first.");
            }

            List<MatchStats> matches = MatchStatsExtension.GetCompMatchStats(user.Val_puuid, nowUtc.AddDays(-days), nowUtc).ToList();
            if (matches.Count == 0)
            {
                return CommandResult.Ok($"No competitive matches in the last {days} days.");
            }

            static string Percentage(double value) => value.ToString("0.##", CultureInfo.InvariantCulture) + "%";
            static string Count(int count) => $"{count} {(count == 1 ? "match" : "matches")}";

            var lines = new List<string>
            {
                $"Competitive headshots over the last {days} days: {Percentage(matches.Average(match => match.Headshots))} ({Count(matches.Count)})"
            };
            lines.AddRange(matches
                .GroupBy(match => string.IsNullOrWhiteSpace(match.Character) ? "Unknown" : match.Character)
                .OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => $"{group.Key}: {Percentage(group.Average(match => match.Headshots))} ({Count(group.Count())})"));
            return CommandResult.Ok(string.Join("\n", lines));
        }
    }
}
