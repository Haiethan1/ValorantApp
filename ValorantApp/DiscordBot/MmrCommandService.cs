using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.GenericExtensions;
using ValorantApp.Valorant;
using ValorantApp.Valorant.Enums;

namespace ValorantApp.DiscordBot
{
    /// <summary>
    /// Embed field values for a user's MMR response, free of Discord.Net types.
    /// </summary>
    public readonly record struct MmrEmbedData(
        string ThumbnailUrl,
        string AuthorName,
        string Title,
        string Description,
        string FooterText,
        string? PeakRank = null
    );

    /// <summary>Outcome of an MMR command: an error message or the data needed to build the embed.</summary>
    public readonly record struct MmrCommandResult(bool Success, string? ErrorMessage, MmrEmbedData? Data)
    {
        public static MmrCommandResult Ok(MmrEmbedData data) => new(true, null, data);

        public static MmrCommandResult Error(string message) => new(false, message, null);
    }

    /// <summary>
    /// The logic of the /mmr and /today slash commands, free of Discord.Net types so it can be tested.
    /// The slash command handler in <see cref="DiscordBotSlashCommands"/> only translates
    /// the interaction and builds the Discord embed.
    /// </summary>
    public class MmrCommandService
    {
        private readonly BaseValorantProgram _program;
        private readonly ILogger<MmrCommandService> _logger;

        public MmrCommandService(BaseValorantProgram program, ILogger<MmrCommandService> logger)
        {
            _program = program;
            _logger = logger;
        }

        public async Task<MmrCommandResult> GetMmr(ulong discordUserId, string discordUsername, ulong channelId)
        {
            if (!TryGetUser(discordUserId, out BaseValorantUser? valorantUser) || valorantUser == null)
            {
                return MmrCommandResult.Error($"Could not find Valorant User for Discord User {discordUsername}");
            }

            // Ensure a user can only query shamebot's users of the same guild.
            if (!valorantUser.IsInChannel(channelId))
            {
                return MmrCommandResult.Error("Valorant user must be connected to this channel to use this command.");
            }

            HenrikResult<MmrV2Json> result;
            try
            {
                result = await valorantUser.GetMMR();
            }
            catch (HttpRequestException e)
            {
                _logger.LogWarning($"{nameof(GetMmr)} - MMR lookup failed: {e.GetType().Name}. See the API log (apilogs.txt) for details.");
                return MmrCommandResult.Error("API connection failed. Please try again.");
            }
            if (result.Status != HenrikStatus.Ok || result.Data == null)
            {
                return MmrCommandResult.Error(result.Status switch
                {
                    HenrikStatus.NotFound => "MMR not found.",
                    HenrikStatus.RateLimited => "API rate limited. Please try again in a minute.",
                    HenrikStatus.Timeout => "API request timed out. Please try again.",
                    _ => "API failed to respond."
                });
            }
            MmrV2Json mmr = result.Data;
            if (mmr.Current_Data != null && (mmr.Current_Data.CurrentTier == null || mmr.Current_Data.CurrentTier < (int)RankEmojis.Iron1))
            {
                return MmrCommandResult.Error("This account is unranked.");
            }

            MmrEmbedData data = new(
                ThumbnailUrl: mmr.Current_Data?.Images?.Small.Safe() ?? "",
                AuthorName: $"{mmr.Name.Safe()}#{mmr.Tag.Safe()}",
                Title: mmr.Current_Data?.CurrentTierPatched.Safe() ?? "",
                Description: $"Current RR: {mmr.Current_Data?.Ranking_In_Tier}",
                FooterText: $"RR Change to last game: {mmr.Current_Data?.Mmr_Change_To_Last_Game}",
                PeakRank: FormatPeakRank(mmr.Highest_Rank)
            );

            return MmrCommandResult.Ok(data);
        }

        private static string? FormatPeakRank(MmrHighestRankJson? peak)
        {
            if (peak?.Tier == null || peak.Tier < (int)RankEmojis.Iron1 || string.IsNullOrWhiteSpace(peak.Patched_Tier))
                return null;

            if (string.IsNullOrWhiteSpace(peak.Season)) return peak.Patched_Tier;

            string season = peak.Season.ToUpperInvariant();
            Match match = Regex.Match(season, @"^E([0-9]{1,4})A([0-9]+)$");
            if (match.Success && int.TryParse(match.Groups[1].Value, out int episode) &&
                int.TryParse(match.Groups[2].Value, out int act))
            {
                if (episode >= 10) episode += 15;
                season = $"Episode {episode} Act {act}";
            }

            return $"{peak.Patched_Tier} ({season})";
        }

        public MmrCommandResult GetToday(ulong discordUserId, string discordUsername, ulong channelId)
        {
            if (!TryGetUser(discordUserId, out BaseValorantUser? user) || user == null)
                return MmrCommandResult.Error($"Could not find Valorant User for Discord User {discordUsername}");
            if (!user.IsInChannel(channelId))
                return MmrCommandResult.Error("Valorant user must be connected to this channel to use this command.");

            DateTime now = _program.NowUtc;
            DateTime boundary = now.Date.AddHours(11);
            if (now < boundary) boundary = boundary.AddDays(-1);
            var matches = user.GetBaseValorantMatch(boundary.AddSeconds(1), now, true).ToList();
            string description;
            if (matches.Count == 0)
            {
                description = "No competitive games since 11:00 UTC. Good luck in your next game!";
            }
            else
            {
                int unknownRr = matches.Count(x => RecapEmbeds.IsRrPending(x.MatchStats, x.Matches.Mode));
                int knownRr = matches.Count(x => ModesExtension.ModeFromString(x.Matches.Mode.Safe()) == Modes.Competitive && !RecapEmbeds.IsRrPending(x.MatchStats, x.Matches.Mode));
                int rrChange = matches.Where(x => !RecapEmbeds.IsRrPending(x.MatchStats, x.Matches.Mode)).Sum(x => x.MatchStats.Rr_change);
                string rrText = unknownRr > 0 && knownRr == 0 ? "RR unknown" : $"{(rrChange >= 0 ? "+" : string.Empty)}{rrChange} RR" + (unknownRr > 0 ? $" ({unknownRr} unknown)" : string.Empty);
                var results = matches.Select(x => MatchStatsExtension.StreakResult(x.MatchStats.Won, x.MatchStats.Team,
                    x.Matches.Blue_Team_Rounds_Won, x.Matches.Red_Team_Rounds_Won, x.Matches.Blue_Team_Win)).ToList();
                int wins = results.Count(x => x == true);
                int losses = results.Count(x => x == false);
                string winRate = wins + losses == 0 ? "n/a" : $"{100.0 * wins / (wins + losses):0.#}%";
                long seconds = matches.Sum(x => (long)x.Matches.Game_Length);
                description = $"Competitive stats since 11:00 UTC\n{rrText}\nTime played: {seconds / 60} minutes\nGames played: {matches.Count}\nWin rate: {winRate} ({wins}-{losses})";
            }
            return MmrCommandResult.Ok(new MmrEmbedData("", $"{user.UserInfo.Val_username}#{user.UserInfo.Val_tagname}", "Today's competitive stats", description, ""));
        }

        private bool TryGetUser(ulong discordUserId, out BaseValorantUser? valorantUser)
        {
            valorantUser = null;

            ValorantUsers? valorantUserDB = ValorantUsersExtension.GetRowDiscordId(discordUserId);
            if (valorantUserDB == null)
            {
                return false;
            }

            valorantUser = _program.GetValorantUser(valorantUserDB.Val_puuid);
            return valorantUser != null;
        }
    }
}
