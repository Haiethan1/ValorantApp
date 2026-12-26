using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.Valorant;
using ValorantApp.Valorant.Enums;

namespace ValorantApp.DiscordBot
{
    public readonly record struct Last10Result(string? ErrorMessage, string Title, string Description);

    public class Last10CommandService
    {
        public Last10Result GetLast10(ulong discordUserId)
        {
            ValorantUsers? user = ValorantUsersExtension.GetRowDiscordId(discordUserId);
            if (user == null)
                return new("No Valorant account is linked to you. Use /addme first.", "", "");

            List<MatchStats> games = MatchStatsExtension.GetLast10Competitive(user.Val_puuid);
            string title = $"Last {games.Count} competitive games";
            if (games.Count == 0)
                return new(null, title, "No competitive games found yet.");

            int wins = games.Count(game => game.Won == true);
            int losses = games.Count(game => game.Won == false);
            int rr = games.Where(game => !RecapEmbeds.IsRrPending(game, "Competitive")).Sum(game => game.Rr_change);
            var lines = games.Select(game =>
            {
                string outcome = game.Won switch { true => "W", false => "L", null => "—" };
                string change = RecapEmbeds.IsRrPending(game, "Competitive") ? "pending" : game.Rr_change.ToString("+0;-0;0");
                string emoji = AgentsExtension.AgentFromString(game.Character).Id();
                string agent = emoji.StartsWith('<') ? $"{emoji} {game.Character}" : game.Character;
                return $"{outcome} | {agent} | RR: {change} | {game.Kills}/{game.Deaths}/{game.Assists} | HS: {game.Headshots:0.00}%";
            });
            return new(null, title, string.Join("\n", lines) + $"\n\nWins-Losses: {wins}-{losses} | Total RR: {rr:+0;-0;0}");
        }
    }
}
