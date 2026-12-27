using Discord;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;
using ValorantApp.GenericExtensions;
using ValorantApp.Valorant.Enums;
using ValorantApp.Valorant.Helpers;

namespace ValorantApp.Valorant
{
    internal class DailyReports
    {
        private readonly IDiscordNotifier _notifier;
        private readonly ILogger<BaseValorantProgram> Logger;
        private readonly TimeProvider _timeProvider;
        private readonly bool _outboxEnabled;
        private readonly Counter<long> _sendFailures;
        private readonly Func<ConcurrentDictionary<string, BaseValorantUser>> _users;
        private readonly Func<bool> _usersLoaded;
        private readonly Func<List<ValorantUsers>> _getGapUsers;
        private readonly Func<Task> _updateDiscordBotConfig;
        private DateTime NowUtc => _timeProvider.GetUtcNow().UtcDateTime;
        internal bool CatchUpDue { get; set; }

        internal DailyReports(IDiscordNotifier notifier, ILogger<BaseValorantProgram> logger, TimeProvider timeProvider, bool outboxEnabled,
            Counter<long> sendFailures, Func<ConcurrentDictionary<string, BaseValorantUser>> users, Func<bool> usersLoaded,
            Func<List<ValorantUsers>> getGapUsers, Func<Task> updateDiscordBotConfig)
        {
            _notifier = notifier;
            Logger = logger;
            _timeProvider = timeProvider;
            _outboxEnabled = outboxEnabled;
            _sendFailures = sendFailures;
            _users = users;
            _usersLoaded = usersLoaded;
            _getGapUsers = getGapUsers;
            _updateDiscordBotConfig = updateDiscordBotConfig;
        }

        internal async Task CatchUpReportsAsync(CancellationToken cancellationToken)
        {
            long? last = DailyReportStatusExtension.GetLastSuccess();
            if (!last.HasValue) { CatchUpDue = false; return; }
            DateTime now = NowUtc;
            DateTime previous = DateTimeOffset.FromUnixTimeSeconds(last.Value).UtcDateTime;
            DateTime boundary = previous.Date.AddHours(11);
            if (boundary <= previous) boundary = boundary.AddDays(1);
            // Older boundaries cannot produce either report.
            while (boundary < now.AddDays(-7)) boundary = boundary.AddDays(1);
            for (; boundary <= now; boundary = boundary.AddDays(1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int failures = _reportChannelFailures;
                if (now - boundary <= TimeSpan.FromDays(3)) await SendDailyReport(boundary);
                EpisodeActInfos? act = EpisodeActExtension.GetEpisodeActInfosForEndDate(boundary);
                if (act != null && now - boundary <= TimeSpan.FromDays(7)) await SendEpisodeActInfoReport(act);
                if (_reportChannelFailures != failures) return;
                DailyReportStatusExtension.SetLastSuccess(new DateTimeOffset(boundary).ToUnixTimeSeconds());
            }
            CatchUpDue = false;
        }

        internal async Task RunDailyCheckAsync()
        {
            EpisodeActInfos? episodeActInfos = EpisodeActExtension.GetEpisodeActInfosForEndDate(NowUtc);
            await SendDueReports(episodeActInfos);
            await _updateDiscordBotConfig();
        }

        private async Task SendDueReports(EpisodeActInfos? episodeActInfos)
        {
            // The daily report always runs: the act report stops at 00:00 UTC, so it cannot cover this morning.
            await SendDailyReport();
            if (episodeActInfos != null)
            {
                await SendEpisodeActInfoReport(episodeActInfos);
            }
        }

        /// <summary>
        /// The `daily-report` CronJob (#274): queues the due reports in the outbox for the running bot to send. Never posts itself.
        /// Returns the process exit code.
        /// </summary>
        internal async Task<int> RunDailyReportJobAsync()
        {
            if (!_outboxEnabled)
            {
                Logger.LogWarning("Daily report job: the outbox is disabled, so no report is posted. Nothing to do.");
                return 0;
            }

            // The window ends at today's 11:00 UTC: an earlier run would queue a partial report under today's dedupe key.
            if (NowUtc.Hour < 11)
            {
                Logger.LogWarning($"Daily report job: refusing to run before 11:00 UTC (now {NowUtc:HH:mm}).");
                return 0;
            }

            if (!_usersLoaded())
            {
                Logger.LogError("Daily report job: users could not be loaded from the database; refusing to record success.");
                return 1;
            }

            if (_getGapUsers().Count > 0)
            {
                Logger.LogInformation("Daily report job deferred until polling backfill completes.");
                return 0;
            }
            int failures = _reportChannelFailures;
            await CatchUpReportsAsync(CancellationToken.None);
            await SendDueReports(EpisodeActExtension.GetEpisodeActInfosForEndDate(NowUtc));
            SendWeeklyStories();
            Logger.LogInformation($"Daily report job: {_reportRowsQueued} row(s) queued, {_reportRowsDuplicate} already queued, {_reportChannelFailures} channel(s) failed.");
            if (_reportChannelFailures == failures)
            {
                DailyReportStatusExtension.SetLastSuccess(_timeProvider.GetUtcNow().ToUnixTimeSeconds());
            }
            // A retry is safe, the dedupe keys skip what already went in.
            return _reportChannelFailures == failures ? 0 : 1;
        }

        private int _reportRowsQueued;
        private int _reportRowsDuplicate;
        private int _reportChannelFailures;

        private void SendWeeklyStories()
        {
            try
            {
                DateTime now = NowUtc;
                DateTime monday = now.Date.AddDays(-((int)now.DayOfWeek + 6) % 7).AddHours(11);
                if (monday > now) monday = monday.AddDays(-7);
                DateTime start = monday.AddDays(-7).AddSeconds(1);
                int week = (int)(monday.Date - DateTime.UnixEpoch).TotalDays / 7;
                var users = _users();
                var players = users.Select(entry =>
                {
                    var user = entry.Value;
                    var matches = user.GetBaseValorantMatch(start, monday, false)
                        .Where(m => ModesExtension.ModeFromString(m.Matches.Mode.Safe()) is not (Modes.Deathmatch or Modes.TeamDeathmatch))
                        .OrderBy(m => m.Matches.Game_Start_Patched_UTC == null).ThenBy(m => m.Matches.Game_Start_Patched_UTC)
                        .Select(m => new WeeklyStories.Match(m.Matches.Match_Id, m.MatchStats.Team,
                            MatchStatsExtension.StreakResult(m.MatchStats.Won, m.MatchStats.Team, m.Matches.Blue_Team_Rounds_Won, m.Matches.Red_Team_Rounds_Won, m.Matches.Blue_Team_Win),
                            ModesExtension.ModeFromString(m.Matches.Mode.Safe()) == Modes.Competitive)).ToList();
                    return (User: user, Player: new WeeklyStories.Player(entry.Key, $"{user.UserInfo.Val_username}#{user.UserInfo.Val_tagname}", user.UserInfo.Disc_id, matches));
                }).ToList();
                foreach (ulong channel in players.Where(p => p.Player.Matches.Count > 0).SelectMany(p => p.User.ChannelIds).Distinct())
                {
                    try
                    {
                        var stories = WeeklyStories.Create(players.Where(p => p.User.IsInChannel(channel)).Select(p => p.Player), week);
                        if (stories.Count == 0) continue;
                        EmbedBuilder embed = new EmbedBuilder().WithTitle("Weekly Stories").WithColor(Color.DarkBlue);
                        foreach (var story in stories) embed.AddField(story.Kind, story.Text);
                        var payload = OutboxEmbedPayload.FromEmbedBuilder(null, embed);
                        for (int i = 0; i < stories.Count; i++)
                        {
                            payload.Fields[i].DiscordUserId = stories[i].DiscordId;
                            payload.Fields[i].SecondDiscordUserId = stories[i].SecondDiscordId;
                        }
                        EnqueueReportPages([payload], channel, $"{monday:yyyy-MM-dd}:weekly");
                    }
                    catch (Exception ex)
                    {
                        _reportChannelFailures++;
                        _sendFailures.Add(1, new KeyValuePair<string, object?>("kind", "daily"));
                        Logger.LogError(ex, $"Weekly report error for channel {channel}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                _reportChannelFailures++;
                _sendFailures.Add(1, new KeyValuePair<string, object?>("kind", "daily"));
                Logger.LogError(ex, "Weekly report data could not be loaded.");
            }
        }

        private async Task SendDailyReport(DateTime? reportEnd = null)
        {
            DateTime nowUTC = NowUtc;
            DateTime endDateUTC = reportEnd ?? new(nowUTC.Year, nowUTC.Month, nowUTC.Day, 11, 0, 0, DateTimeKind.Utc);
            DateTime startDateUTC = endDateUTC.AddDays(-1).AddSeconds(1);

            Logger.LogInformation($"Starting {nameof(SendDailyReport)}: {startDateUTC} - {endDateUTC} UTC");

            Dictionary<string, (int, EmbedFieldBuilder)> embedFieldBuildersPuuid = SetupReport(startDateUTC, endDateUTC);

            await SendReport("Daily Report Summary", endDateUTC.Date == nowUTC.Date ? "Let's see who played today.." : $"Matches for {endDateUTC:yyyy-MM-dd} UTC.", embedFieldBuildersPuuid, $"{endDateUTC:yyyy-MM-dd}:daily");
        }

        private static string ActReportTitle(EpisodeActInfos act) => $"{act} Report Summary";

        private const string ActReportDescription = "Congratulations on another Episode/Act finished!\nGood luck on the next split!";

        /// <summary>DEV ONLY (/devdailyreport): the daily report over the last <paramref name="days"/> days. Returns how many players played.</summary>
        internal async Task<int> SendDevReport(int days, bool actReport = false)
        {
            DateTime end = NowUtc;
            if (actReport)
            {
                // The act-end report for the act running now, so it can be tried before the act's last day.
                EpisodeActInfos? act = EpisodeActExtension.GetEpisodeActInfosForDate(end);
                if (act == null)
                {
                    return 0;
                }

                var actFields = SetupReport(act.StartDate, act.EndDate);
                await SendReport(ActReportTitle(act), ActReportDescription, actFields, $"dev:{OutboxExtension.FormatUtc(end)}:act");
                return actFields.Count;
            }

            var fields = SetupReport(end.AddDays(-days), end);
            // A key per invocation, so the outbox dedupe never swallows a repeat test.
            await SendReport("Daily Report Summary", "Let's see who played today..", fields, $"dev:{OutboxExtension.FormatUtc(end)}:daily");
            return fields.Count;
        }

        private async Task SendEpisodeActInfoReport(EpisodeActInfos episodeActInfos)
        {
            Logger.LogInformation($"Starting {nameof(SendEpisodeActInfoReport)}: {episodeActInfos}");

            Dictionary<string, (int, EmbedFieldBuilder)> embedFieldBuildersPuuid = SetupReport(episodeActInfos.StartDate, episodeActInfos.EndDate);

            await SendReport(ActReportTitle(episodeActInfos), ActReportDescription, embedFieldBuildersPuuid, $"{episodeActInfos.EndDate:yyyy-MM-dd}:act");
        }

        /// <summary>
        /// Set up report fields for every user in a specified time period
        /// </summary>
        /// <param name="startDateUTC"></param>
        /// <param name="endDateUTC"></param>
        /// <returns>A dictionary of puuid, (rr change, embed field). RR change added for sorting.</returns>
        private Dictionary<string, (int, EmbedFieldBuilder)> SetupReport(DateTime startDateUTC, DateTime endDateUTC)
        {
            ConcurrentDictionary<string, BaseValorantUser> users = _users();
            Dictionary<string, (int, EmbedFieldBuilder)> embedFieldBuildersPuuid = [];

            foreach (KeyValuePair<string, BaseValorantUser> entry in users)
            {
                string puuid = entry.Key;
                BaseValorantUser user = entry.Value;

                IEnumerable<BaseValorantMatch> seasonMatchStats = user.GetBaseValorantMatch(startDateUTC, endDateUTC, false);
                List<BaseValorantMatch> sortedSeasonMatchStats = seasonMatchStats
                    .OrderBy(matchStat => matchStat.Matches.Game_Start_Patched_UTC == null)
                    .ThenBy(matchStat => matchStat.Matches.Game_Start_Patched_UTC)
                    .ToList();
                if (sortedSeasonMatchStats.Count == 0)
                {
                    continue;
                }

                List<BaseValorantMatch> competitiveMatches = sortedSeasonMatchStats
                    .Where(x => ModesExtension.ModeFromString(x.Matches.Mode.Safe()) == Modes.Competitive).ToList();
                List<BaseValorantMatch> matchesWithReportStats = sortedSeasonMatchStats
                    .Where(x => ModesExtension.ModeFromString(x.Matches.Mode.Safe()) is not (Modes.Deathmatch or Modes.TeamDeathmatch)).ToList();
                List<BaseValorantMatch> matchesWithShots = matchesWithReportStats
                    .Where(x => x.MatchStats.Headshots != 0 || x.MatchStats.Bodyshots != 0).ToList();

                // Field properties
                int startingTier = competitiveMatches.FirstOrDefault(x => (x.MatchStats.Current_Tier ?? 0) != 0)?.MatchStats.Current_Tier ?? 0;
                int endTier = competitiveMatches.LastOrDefault(x => (x.MatchStats.New_Tier ?? 0) != 0)?.MatchStats?.New_Tier ?? 0;
                int unknownRr = competitiveMatches.Count(x => RecapEmbeds.IsRrPending(x.MatchStats, x.Matches.Mode));
                if (unknownRr > 0)
                {
                    var latestTier = competitiveMatches.LastOrDefault(x => (x.MatchStats.New_Tier ?? 0) != 0 || (x.MatchStats.Current_Tier ?? 0) != 0)?.MatchStats;
                    endTier = (latestTier?.New_Tier ?? 0) != 0 ? latestTier!.New_Tier!.Value : latestTier?.Current_Tier ?? 0;
                }
                int knownRr = competitiveMatches.Count(x => !RecapEmbeds.IsRrPending(x.MatchStats, x.Matches.Mode));
                int rrChange = competitiveMatches.Where(x => !RecapEmbeds.IsRrPending(x.MatchStats, x.Matches.Mode)).Sum(x => x.MatchStats.Rr_change);
                string rrText = unknownRr > 0 && knownRr == 0 ? "RR unknown" : $"{(rrChange >= 0 ? "+" : string.Empty)}{rrChange} RR" + (unknownRr > 0 ? $" ({unknownRr} unknown)" : string.Empty);
                int kills = sortedSeasonMatchStats.Sum(x => x.MatchStats.Kills);
                int deaths = sortedSeasonMatchStats.Sum(x => x.MatchStats.Deaths);
                int assists = sortedSeasonMatchStats.Sum(x => x.MatchStats.Assists);
                int aces = matchesWithReportStats.Sum(x => x.MatchStats.Aces);
                int numMatches = sortedSeasonMatchStats.Count();
                int numMinutes = (int)Math.Floor(TimeSpan.FromSeconds(sortedSeasonMatchStats.Sum(x => x.Matches.Game_Length)).TotalMinutes);
                string mostSelectedAgent = sortedSeasonMatchStats
                        .GroupBy(match => match.MatchStats.Character) // Group matches by agent
                        .OrderByDescending(group => group.Count()) // Order groups by count in descending order
                        .FirstOrDefault()?.Key ?? string.Empty;
                string kda = $"{kills}/{deaths}/{assists}";
                double averageHeadshots = matchesWithShots.Count > 0 ? matchesWithShots.Average(x => x.MatchStats.Headshots) : 0;
                double averageBodyshots = matchesWithShots.Count > 0 ? matchesWithShots.Average(x => x.MatchStats.Bodyshots) : 0;
                double averageLegshots = 100.0 - (averageHeadshots + averageBodyshots);
                string touchGrass = numMinutes / (endDateUTC - startDateUTC).TotalMinutes * 100 > ValorantConstants.TOUCH_GRASS_THRESHOLD_PERCENT ? $" {MemeEmojisEnum.TouchGrass.Id()}" : string.Empty;
                string toeShooter = matchesWithShots.Count > 0 && averageLegshots >= ValorantConstants.LEGSHOT_THRESHOLD_PERCENT && averageLegshots != 100.0 ? $" {MemeEmojisEnum.ToeShooter.Id()}" : string.Empty;

                Logger.LogInformation($@"{nameof(SetupReport)}: {user.UserInfo.Val_username}#{user.UserInfo.Val_tagname}
                        StartingTier = {startingTier}
                        EndTier = {endTier}
                        RR = {rrChange}
                        NumMatches = {numMatches}
                        NumMinutes = {numMinutes}
                        Aces = {aces}
                        KDA = {kda}
                        MostSelectedAgent = {mostSelectedAgent}
                        AverageHeadshots = {averageHeadshots:0.##}
                        AverageBodyshots = {averageBodyshots:0.##}");

                EmbedFieldBuilder field = new()
                {
                    Name = $"{user.UserInfo.Val_username}#{user.UserInfo.Val_tagname}{touchGrass}{toeShooter}" +
                    (competitiveMatches.Count > 0 ? $" {((RankEmojis)startingTier).Id()} {MemeEmojisEnum.ArrowRight.Id()} {((RankEmojis)endTier).Id()} {rrText}" : string.Empty),
                    Value = $"Matches: {numMatches} | Minutes: {numMinutes} | Aces: {aces}" +
                    $"\nK/D/A: {kda} | Most Played: {AgentsExtension.AgentFromString(mostSelectedAgent).Id()}" +
                    (matchesWithShots.Count > 0 ? $"\nHeadshot: {averageHeadshots:0.##}% | Bodyshot: {averageBodyshots:0.##}%" : "\nHeadshot: n/a | Bodyshot: n/a")
                };

                embedFieldBuildersPuuid.Add(puuid, (rrChange, field));
            }

            return embedFieldBuildersPuuid;
        }

        // Discord caps an embed at 6000 total characters; keep a margin below it.
        private const int MaxEmbedTotalLength = 5900;

        private static EmbedBuilder NewReportEmbed(string title, string description, int pageNumber) =>
            new EmbedBuilder()
                .WithTitle($"{title} - Page {pageNumber}")
                .WithDescription(description)
                .WithColor(Color.DarkBlue);

        /// <summary>
        /// Splits report fields into embed pages. A new page starts at 20 fields, or when the next field would
        /// push the embed past <see cref="MaxEmbedTotalLength"/> characters.
        /// </summary>
        internal static List<EmbedBuilder> BuildReportPages(string title, string description, IEnumerable<EmbedFieldBuilder> fields)
        {
            List<EmbedBuilder> pages = [];
            EmbedBuilder embed = NewReportEmbed(title, description, 1);

            foreach (EmbedFieldBuilder field in fields)
            {
                int fieldLength = (field.Name?.Length ?? 0) + (field.Value?.ToString()?.Length ?? 0);
                if (embed.Fields.Count > 0 && (embed.Fields.Count >= 20 || embed.Length + fieldLength > MaxEmbedTotalLength))
                {
                    pages.Add(embed);
                    embed = NewReportEmbed(title, description, pages.Count + 1);
                }
                embed.AddField(field);
            }

            if (embed.Fields.Count > 0)
            {
                pages.Add(embed);
            }
            return pages;
        }

        /// <summary>
        /// Sends a message to all users
        /// Embeds cap at 25 fields. If there are more than 20, create a new embed (or page with pagination)
        /// TODO: Add pagination here
        /// </summary>
        private async Task SendReport(string title, string description, Dictionary<string, (int, EmbedFieldBuilder)> embedFieldBuildersPuuid, string reportKey)
        {
            ConcurrentDictionary<string, BaseValorantUser> users = _users();
            HashSet<ulong> channelsToSend = [];
            foreach (string puuid in embedFieldBuildersPuuid.Keys)
            {
                if (users.TryGetValue(puuid, out BaseValorantUser? user))
                {
                    channelsToSend.UnionWith(user.ChannelIds);
                }
            }

            foreach (ulong channelId in channelsToSend)
            {
                try
                {
                    var fieldByChannels = embedFieldBuildersPuuid
                    .Where(x => users.TryGetValue(x.Key, out BaseValorantUser? user) && user.IsInChannel(channelId))
                    .OrderByDescending(x => x.Value.Item1)
                    .ToList();

                    List<EmbedBuilder> pages = BuildReportPages(title, description, fieldByChannels.Select(x => x.Value.Item2));
                    int fieldIndex = 0;
                    List<OutboxEmbedPayload> payloads = new();
                    foreach (EmbedBuilder page in pages)
                    {
                        OutboxEmbedPayload reportPayload = OutboxEmbedPayload.FromEmbedBuilder(null, page);
                        foreach (OutboxEmbedField field in reportPayload.Fields)
                            field.DiscordUserId = users[fieldByChannels[fieldIndex++].Key].UserInfo.Disc_id;
                        payloads.Add(reportPayload);
                    }
                    if (_outboxEnabled)
                    {
                        EnqueueReportPages(payloads, channelId, reportKey);
                        continue;
                    }

                    foreach (OutboxEmbedPayload page in payloads)
                    {
                        OutboxEmbedPayload? filtered = await page.FilterDepartedAsync(channelId, _notifier);
                        if (filtered != null) await _notifier.SendEmbedAsync(channelId, filtered.Text, filtered.ToEmbedBuilder());
                    }
                }
                catch (Exception ex)
                {
                    _reportChannelFailures++;
                    _sendFailures.Add(1, new KeyValuePair<string, object?>("kind", "daily"));
                    Logger.LogError(ex, $"Daily report error for channel {channelId}: {ex.Message}");
                }
            }
        }

        // dedupe_key is per report day, type, channel and page, so a doubled run cannot double-post.
        // shortcut: a page in retry backoff can post after later pages, and a same-day rerun that grew a page posts just that page;
        // key and order the pages together if reports ever run long (over 20 players in a channel).
        private void EnqueueReportPages(List<OutboxEmbedPayload> pages, ulong channelId, string reportKey)
        {
            string nowIso = OutboxExtension.FormatUtc(NowUtc);
            int inserted = OutboxExtension.InsertRows(pages.Select((page, i) => new Outbox(
                kind: Outbox.KindDailyReport,
                target_channel_id: channelId,
                payload_json: page.ToJson(),
                dedupe_key: $"{Outbox.KindDailyReport}:{reportKey}:{channelId}:p{i + 1}",
                status: Outbox.StatusPending,
                attempts: 0,
                next_attempt_at: nowIso,
                last_error: null,
                created_at: nowIso,
                sent_at: null)));
            _reportRowsQueued += inserted;
            _reportRowsDuplicate += pages.Count - inserted;
        }

    }
}
