using Discord;
using Microsoft.Extensions.Logging;
using ValorantApp.Database.Tables;
using ValorantApp.GenericExtensions;
using ValorantApp.Valorant.Enums;
using ValorantApp.Valorant.Helpers;

namespace ValorantApp.Valorant
{
    internal class RecapEmbeds
    {
        private readonly ILogger<BaseValorantProgram> Logger;

        internal RecapEmbeds(ILogger<BaseValorantProgram> logger)
        {
            Logger = logger;
        }

        internal static bool IsRrPending(MatchStats stats, string? mode) =>
            ModesExtension.ModeFromString(mode.Safe()) == Modes.Competitive
            && (stats.Current_Tier ?? 0) != 0
            && (stats.New_Tier ?? 0) == 0;

        internal static string RrText(MatchStats stats, string? mode, bool unavailable)
        {
            if (!IsRrPending(stats, mode))
            {
                return stats.Rr_change.ToString();
            }

            return unavailable ? "unavailable" : "⏳ pending";
        }

        internal (string userUpdated, EmbedBuilder embed, string matchId, long? matchEndUnix)? BuildMatchRecapEmbed(List<BaseValorantMatch> baseValorantMatches, IReadOnlyDictionary<string, int>? streaks = null)
        {
            if (baseValorantMatches == null || baseValorantMatches.Count == 0)
            {
                Logger.LogWarning("SendScheduledMessage: Match list is null or empty, stopping send.");
                return null;
            }

            bool isSingleUser = baseValorantMatches.Count == 1;

            MatchStats setupMatchStats = baseValorantMatches.First().MatchStats;
            Matches setupMatches = baseValorantMatches.First().Matches;

            string thumbnailUrl = isSingleUser
                ? $"{AgentsExtension.AgentFromString(setupMatchStats.Character).ImageURLFromAgent()}"
                : MapsExtension.MapFromString(setupMatches.Map.Safe()).ImageUrlFromMap();

            EmbedBuilder embed = new EmbedBuilder()
                .WithThumbnailUrl(thumbnailUrl)
                .WithTitle($"{ModesExtension.ModeFromString(setupMatches.Mode.Safe().ToLower()).StringFromMode()} - {setupMatches.Map.Safe()}");

            string userUpdated = "";
            foreach (BaseValorantMatch match in baseValorantMatches)
            {
                userUpdated += isSingleUser ? $"<@{match.UserInfo.Disc_id}>" : $"<@{match.UserInfo.Disc_id}> ";

                match.LogMatch();

                SetUpPlayerField(embed, match.MatchStats, match.Matches, match.UserInfo, streaks != null && streaks.TryGetValue(match.UserInfo.Val_puuid, out int streak) ? streak : 0);
            }

            SetUpMatchInfo(embed, setupMatchStats, setupMatches);
            long? matchEndUnix = setupMatches.Game_Start is long gameStart ? gameStart + setupMatches.Game_Length : null;
            return (userUpdated, embed, setupMatches.Match_Id, matchEndUnix);
        }

        private static void SetUpPlayerField(EmbedBuilder embed, MatchStats stats, Matches matches, ValorantUsers userInfo, int streak)
        {
            double legshots = 100.0 - (stats.Headshots + stats.Bodyshots);
            string streakLine = ModesExtension.ModeFromString(matches.Mode.Safe()) == Modes.Competitive && Math.Abs(streak) >= 3
                ? $"{(streak > 0 ? "🔥 Win" : "🥶 Loss")} streak: {Math.Abs(streak)}\n" : "";
            EmbedFieldBuilder embedField = new()
            {
                Name = $"{AgentsExtension.AgentFromString(stats.Character).Id()} {userInfo.Val_username} | {((RankEmojis)(stats.Current_Tier ?? 0)).Id()}" +
                $"{(stats.MVP ? $" {MemeEmojisEnum.Sparkles.Id()}" : "")}" +
                $"{(legshots >= ValorantConstants.LEGSHOT_THRESHOLD_PERCENT && legshots != 100.0 ? $" {MemeEmojisEnum.ToeShooter.Id()}" : "")}",
                Value = $"Combat Score: {stats.Score / matches.Rounds_Played}, K/D/A: {stats.Kills}/{stats.Deaths}/{stats.Assists}\n{streakLine}Headshot: {stats.Headshots:0.00}%, RR: {RrText(stats, matches.Mode, unavailable: false)}"
            };
            embed.AddField(embedField);
        }

        private static void SetUpMatchInfo(EmbedBuilder embed, MatchStats matchStats, Matches matches)
        {
            string rounds = string.Equals(matchStats.Team, "blue", StringComparison.InvariantCultureIgnoreCase)
                ? $"{matches.Blue_Team_Rounds_Won ?? 0} : {matches.Red_Team_Rounds_Won ?? 0}"
                : $"{matches.Red_Team_Rounds_Won ?? 0} : {matches.Blue_Team_Rounds_Won ?? 0}";

            string averageRank = string.Equals(matchStats.Team, "blue", StringComparison.InvariantCultureIgnoreCase)
                ? $"{((RankEmojis)(matches.Blue_Team_Average_Rank ?? 0)).Id()} : {((RankEmojis)(matches.Red_Team_Average_Rank ?? 0)).Id()}"
                : $"{((RankEmojis)(matches.Red_Team_Average_Rank ?? 0)).Id()} : {((RankEmojis)(matches.Blue_Team_Average_Rank ?? 0)).Id()}";

            EmbedFieldBuilder matchInfo = new()
            {
                Name = "__" + " ".Repeat(40) + "__" + "\n\nMatch Stats",
                Value = $"<t:{matches.Game_Start ?? 0}:f>, {Math.Floor(TimeSpan.FromSeconds(matches.Game_Length).TotalMinutes)} minutes\nRounds {rounds}\nAverage Ranks {averageRank}"
            };
            embed.AddField(matchInfo);

            bool didTeamWin = string.Equals(matchStats.Team, "blue", StringComparison.InvariantCultureIgnoreCase)
                ? matches.Blue_Team_Win ?? false
                : !matches.Blue_Team_Win ?? false;
            embed.WithColor(matches.Blue_Team_Rounds_Won == matches.Red_Team_Rounds_Won ? Color.DarkerGrey : didTeamWin ? Color.Green : Color.Red);
            embed.WithUrl($"https://tracker.gg/valorant/match/{matches.Match_Id}");
        }

        internal (string userUpdated, EmbedBuilder embed) BuildRankChangeEmbed(ValorantUsers userInfo, int previousTier, int currentTier, IEnumerable<BaseValorantMatch> seasonMatchStats)
        {
            IEnumerable<BaseValorantMatch> seasonMatchStatsPreviousTier = seasonMatchStats.Where(x => x.MatchStats.Current_Tier?.Equals((byte)previousTier) ?? false);

            string userUpdated = $"<@{userInfo.Disc_id}>";
            string arrowIcon = currentTier - previousTier == 2 ? $"{MemeEmojisEnum.ArrowDoubleUp.Id()}"
                : currentTier > previousTier
                    ? $"{MemeEmojisEnum.ArrowUp.Id()}"
                    : $"{MemeEmojisEnum.ArrowDown.Id()}";
            int kills = seasonMatchStatsPreviousTier.Sum(x => x.MatchStats.Kills);
            int deaths = seasonMatchStatsPreviousTier.Sum(x => x.MatchStats.Deaths);
            int assists = seasonMatchStatsPreviousTier.Sum(x => x.MatchStats.Assists);
            string numberOfMatchesAtPreviousTier = seasonMatchStatsPreviousTier.Count().ToString();
            string numberOfMinutesAtPreviousTier = Math.Floor(TimeSpan.FromSeconds(seasonMatchStatsPreviousTier.Sum(x => x.Matches.Game_Length)).TotalMinutes).ToString();
            string mostSelectedAgent = seasonMatchStatsPreviousTier
                .GroupBy(m => m.MatchStats.Character) // Group matches by agent
                .OrderByDescending(group => group.Count()) // Order groups by count in descending order
                .FirstOrDefault()?.Key ?? "";
            string kda = $"{kills}/{deaths}/{assists}";
            // DefaultIfEmpty: no matches at the old tier in the current act (just after an act change, or no act in the table) must not throw.
            double averageHeadshots = seasonMatchStatsPreviousTier.Select(x => (double)x.MatchStats.Headshots).DefaultIfEmpty(0).Average();
            double averageBodyshots = seasonMatchStatsPreviousTier.Select(x => (double)x.MatchStats.Bodyshots).DefaultIfEmpty(0).Average();
            double averageLegshots = 100.0 - (averageHeadshots + averageBodyshots);
            string clown = previousTier > currentTier ? $" {MemeEmojisEnum.Clown.Id()}" : $" {MemeEmojisEnum.Sunglasses.Id()}";
            string toeShooter = averageLegshots >= ValorantConstants.LEGSHOT_THRESHOLD_PERCENT && averageLegshots != 100.0 ? $" {MemeEmojisEnum.ToeShooter.Id()}" : "";

            Logger.LogInformation($@"{nameof(BaseValorantProgram.UpdateCurrentTierAllUsers)}: {userInfo.Val_username}#{userInfo.Val_tagname}
                        PreviousTier = {previousTier}
                        CurrentTier = {currentTier}
                        KDA = {kda}
                        MostSelectedAgent = {mostSelectedAgent}
                        NumberOfMatchesAtPreviousTier = {numberOfMatchesAtPreviousTier}
                        NumberOfMinutesAtPreviousTier = {numberOfMinutesAtPreviousTier}
                        AverageHeadshots = {averageHeadshots:0.##}
                        AverageBodyshots = {averageBodyshots:0.##}");

            EmbedBuilder embed = new EmbedBuilder()
                .WithThumbnailUrl($"{AgentsExtension.AgentFromString(mostSelectedAgent).ImageURLFromAgent()}")
                .WithTitle($"{userInfo.Val_username}#{userInfo.Val_tagname}{clown}{toeShooter}")
                .WithDescription($"{((RankEmojis)previousTier).Id()} {arrowIcon} {((RankEmojis)currentTier).Id()}")
                .AddField($"{((RankEmojis)previousTier).ToDescriptionString()} Competitive Stats", $"Matches: {numberOfMatchesAtPreviousTier} | Minutes: {numberOfMinutesAtPreviousTier}\nK/D/A: {kda}\nHeadshot: {averageHeadshots:0.##}% | Bodyshot: {averageBodyshots:0.##}%");

            return (userUpdated, embed);
        }
    }
}
