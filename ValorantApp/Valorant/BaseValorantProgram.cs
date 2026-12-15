using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;
using ValorantApp.GenericExtensions;
using ValorantApp.GenericUtils;
using ValorantApp.HenrikJson;
using ValorantApp.Valorant.Enums;
using ValorantApp.Valorant.Helpers;

namespace ValorantApp.Valorant
{
    public class BaseValorantProgram : IDisposable
    {
        private static readonly object DbLock = new object();

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IDiscordNotifier _notifier;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<BaseValorantProgram> Logger;

        /// <summary>Current UTC time from the injected clock (the system clock in production).</summary>
        private DateTime NowUtc => _timeProvider.GetUtcNow().UtcDateTime;

        // Scraped at /metrics (#176). No names, PUUIDs or channel IDs in labels.
        internal Meter Meter { get; } = new("ValorantApp");
        private readonly Histogram<double> _tickDuration;
        private readonly Counter<long> _matchesFound, _pollFailures, _sendFailures;

        public BaseValorantProgram(IDiscordNotifier notifier, IHttpClientFactory httpClientFactory, ILogger<BaseValorantProgram> logger, TimeProvider? timeProvider = null)
        {
            Users = new();
            QueueUsers = new();
            _httpClientFactory = httpClientFactory;
            _notifier = notifier;
            _timeProvider = timeProvider ?? TimeProvider.System;
            Logger = logger;
            _tickDuration = Meter.CreateHistogram<double>("poll.tick.duration", "s");
            _matchesFound = Meter.CreateCounter<long>("matches.found");
            _pollFailures = Meter.CreateCounter<long>("poll.player.failures");
            _sendFailures = Meter.CreateCounter<long>("discord.send.failures");
            // Read on the scrape thread, so it keeps rising while the poller is hung.
            Meter.CreateObservableGauge("poll.seconds.since.last.tick", () =>
            {
                long last = Interlocked.Read(ref _lastTickFinished);
                return last == 0 ? 0 : Stopwatch.GetElapsedTime(last).TotalSeconds;
            });
            Meter.CreateObservableGauge("players.tracked", () => Users.Count);
            _dailyLastSuccessUnix = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
            Meter.CreateObservableGauge("daily.report.last.success.timestamp", () => Interlocked.Read(ref _dailyLastSuccessUnix));
            ReloadFromDB();
        }

        /// <summary>
        /// Starts the poll and daily timers. Called once from <c>ValorantApp.RunBotAsync</c>; the constructor no longer
        /// starts timers, so tests can build the program and drive ticks themselves. Safe to call more than once.
        /// </summary>
        public void Start(TimeSpan? pollInitialDelay = null, TimeSpan? pollInterval = null, TimeSpan? stallLimit = null, Action? onStall = null)
        {
            lock (SendMessageTimerLock)
            {
                if (ScheduledMessageTimer != null || _disposed)
                {
                    return;
                }

                _pollInterval = pollInterval ?? DefaultPollInterval;
                ScheduledMessageTimer = new Timer(SendScheduledMessageTimer, null, pollInitialDelay ?? DefaultPollInitialDelay, _pollInterval);
                DailyCheckTimer = new Timer(SendDailyCheckTimer, null, TimerUtils.TimeSpanUntilUTC(11, 0, 0, NowUtc), TimeSpan.FromDays(1));

                _lastTickFinished = Stopwatch.GetTimestamp();
                new Thread(() => WatchPolling(stallLimit ?? DefaultStallLimit, onStall ?? ExitForRestart)) { IsBackground = true, Name = "PollWatchdog" }.Start();
            }
        }

        #region Globals

        private ConcurrentDictionary<string, BaseValorantUser> Users { get; set; }

        private Queue<string> QueueUsers { get; set; }

        private static readonly object QueueUsersLock = new();

        private static readonly TimeSpan DefaultPollInitialDelay = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMinutes(0.5);
        private TimeSpan _pollInterval = DefaultPollInterval;

        private Timer? ScheduledMessageTimer;
        private readonly object SendMessageTimerLock = new();

        private Timer? DailyCheckTimer;

        private bool _disposed;

        // Counts for the "Poll tick finished" line. Ticks never overlap, so plain fields are enough.
        private int _tickPolled, _tickMatches, _tickFailed;

        private static readonly TimeSpan DefaultStallLimit = TimeSpan.FromMinutes(10);
        private long _lastTickFinished;
        // Starts at construction so an alert on its age can't fire before the first run after a restart (#235).
        private long _dailyLastSuccessUnix;
        private readonly ManualResetEventSlim _watchdogStop = new();

        #endregion

        #region Methods

        #region Get

        public BaseValorantUser? GetValorantUser(string puuid)
        {
            if (Users.TryGetValue(puuid, out BaseValorantUser? valorantUser))
            {
                return valorantUser;
            }
            else
            {
                Logger.LogError($"Could not find Valorant user with PUUID: {puuid}");
                return null;
            }
        }

        public bool ContainsValorantUser(string puuid)
        {
            return Users.ContainsKey(puuid);
        }

        #endregion

        #region Create users

        /// <summary>
        /// Will query the ValorantUsers DB for all users and initialize tracking for them.
        /// Expensive!
        /// </summary>
        /// <returns></returns>
        private bool CreateAllUsers()
        {
            if (Users == null)
            {
                return false;
            }

            try
            {
                List<ValorantUsers> allValorantUsers = ValorantUsersExtension.GetAllRows();

                foreach (ValorantUsers user in allValorantUsers)
                {
                    if (Users.ContainsKey(user.Val_puuid))
                    {
                        continue;
                    }

                    Users.TryAdd(user.Val_puuid, new BaseValorantUser(user, _httpClientFactory, Logger));
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, ex.Message);
                return false;
            }
        }

        [Obsolete]
        public bool CreateUser(string puuid)
        {
            if (Users == null)
            {
                return false;
            }

            try
            {
                ValorantUsers? valorantUser = ValorantUsersExtension.GetRow(puuid);
                if (valorantUser == null || Users.ContainsKey(valorantUser.Val_puuid))
                {
                    return false;
                }

                Users.TryAdd(valorantUser.Val_puuid, new BaseValorantUser(valorantUser, _httpClientFactory, Logger));

                return true;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, ex.Message);
                return false;
            }
        }

        #endregion

        #region Delete users

        public bool DeleteUser(string puuid)
        {
            BaseValorantUser? valorantUser = GetValorantUser(puuid);
            if (valorantUser == null)
            {
                return false;
            }

            valorantUser.DeleteUser();
            ReloadFromDB();
            return true;
        }

        #endregion Delete users

        #region Queue

        public void EnqueueAllUsers()
        {
            lock (QueueUsersLock)
            {
                QueueUsers.Clear();
                if (Users == null || Users.IsEmpty)
                {
                    return;
                }

                foreach (KeyValuePair<string, BaseValorantUser> user in Users)
                {
                    QueueUsers.Enqueue(user.Key);
                }
            }
        }

        #endregion Queue

        #region Reloads

        public void ReloadFromDB()
        {
            ReloadUsers();
            ReloadQueue();
        }

        private void ReloadUsers()
        {
            Users.Clear();
            CreateAllUsers();
        }

        private void ReloadQueue()
        {
            EnqueueAllUsers();
        }

        #endregion

        #region Check matches

        public async void SendScheduledMessageTimer(object? state)
        {
            StopScheduledMessageTimer();
            try
            {
                await SendScheduledMessage();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Error: {nameof(SendScheduledMessageTimer)} - {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _lastTickFinished, Stopwatch.GetTimestamp());
                StartScheduledMessageTimer();
            }
        }

        /// <summary>
        /// Runs one poll tick on demand (no timer involved). Exceptions propagate, unlike the timer wrapper.
        /// Used by tests.
        /// </summary>
        internal Task RunPollTickAsync() => SendScheduledMessage();

        private async Task SendScheduledMessage()
        {
            long started = Stopwatch.GetTimestamp();
            _tickPolled = _tickMatches = _tickFailed = 0;
            bool aborted = false;
            try
            {
                await SendNewMatches();
            }
            catch
            {
                aborted = true;
                throw;
            }
            finally
            {
                _tickDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
                _matchesFound.Add(_tickMatches);
                _pollFailures.Add(_tickFailed);
                // Zero, so the series exists before the first failure.
                _sendFailures.Add(0, new KeyValuePair<string, object?>("kind", "recap"));
                _sendFailures.Add(0, new KeyValuePair<string, object?>("kind", "daily"));
                // The digest counts ticks by this line (tools/digest/digest.py).
                Logger.LogInformation($"Poll tick finished in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0}s: {_tickPolled} players polled, {_tickMatches} new matches, {_tickFailed} failed.{(aborted ? " Aborted." : "")}");
            }
        }

        private async Task SendNewMatches()
        {
            ConcurrentDictionary<string, BaseValorantMatch> usersMatchStats;
            UpdateMatchQueueUsers(out usersMatchStats);

            if (usersMatchStats == null || usersMatchStats.IsEmpty)
            {
                return;
            }

            HashSet<string> matchIds = [];
            foreach (BaseValorantMatch match in usersMatchStats.Values)
            {
                matchIds.Add(match.Matches.Match_Id);
            }
            _tickMatches = matchIds.Count;

            foreach (string matchid in matchIds)
            {
                List<BaseValorantMatch> sortedByMatch = usersMatchStats.Values.Where(x => x.Matches.Match_Id == matchid).ToList();

                HashSet<ulong> channelsToSend = [];
                sortedByMatch.ForEach(x => channelsToSend.UnionWith(GetValorantUser(x.UserInfo.Val_puuid)?.ChannelIds ?? []));

                foreach (ulong channelId in channelsToSend)
                {
                    List<BaseValorantMatch> sortedByMatchAndChannel = sortedByMatch.Where(x => GetValorantUser(x.UserInfo.Val_puuid)?.IsInChannel(channelId) ?? false).ToList();
                    sortedByMatchAndChannel.Sort((x, y) => y.MatchStats.Score.CompareTo(x.MatchStats.Score));

                    if (sortedByMatchAndChannel.Count == 0)
                    {
                        Logger.LogError($"{nameof(SendScheduledMessage)}: Found 0 match stats for match id - {matchid}. Should never get to this.");
                        continue;
                    }

                    try
                    {
                        await SendMatchRecap(sortedByMatchAndChannel, channelId);
                    }
                    catch (Exception ex)
                    {
                        _sendFailures.Add(1, new KeyValuePair<string, object?>("kind", "recap"));
                        // One failing channel must not drop the other recaps or the tier update. The match is already stored, so this recap is not retried (#193).
                        Logger.LogError(ex, $"{nameof(SendMatchRecap)}: Failed to send recap for match id {matchid} to channel {channelId} (Discord code {(ex as Discord.Net.HttpException)?.DiscordCode}). {ex.Message}");
                    }
                }
            }

            await UpdateCurrentTierAllUsers([.. usersMatchStats.Values]);

            return;
        }

        public bool UpdateMatchQueueUsers(out ConcurrentDictionary<string, BaseValorantMatch> userMatchStats)
        {
            lock (QueueUsersLock)
            {
                userMatchStats = new ConcurrentDictionary<string, BaseValorantMatch>();
                if (Users.IsNullOrEmpty() || QueueUsers.IsNullOrEmpty())
                {
                    return false;
                }

                IEnumerable<string> queueUsers = QueueUsers.DequeueCount(15).ToList();
                if (queueUsers.IsNullOrEmpty())
                {
                    return false;
                }

                _tickPolled = queueUsers.Count();

                try
                {
                    (Dictionary<string, Task<MatchJson?>>, Dictionary<string, MmrHistoryJson>) MatchStatsAndMMRHistories = GetQueueUsersMatchStats(queueUsers).Result;
                    // TODO: this will skip a users match if they have multiple entries
                    // an example of multiple entries - restarts app, 3 games have passed with different users.
                    Dictionary<string, Task<MatchJson?>> matchTasks = MatchStatsAndMMRHistories.Item1;
                    Dictionary<string, MmrHistoryJson> matchHistories = MatchStatsAndMMRHistories.Item2;

                    foreach (string userId in queueUsers)
                    {
                        BaseValorantUser? user = GetValorantUser(userId);
                        if (user == null)
                        {
                            continue;
                        }
                        try
                        {
                            if (!matchTasks.ContainsKey(user.Puuid))
                            {
                                Logger.LogWarning($"MatchTasks not found for PUUID: {user.Puuid}");
                                continue;
                            }
                            MatchJson? match = matchTasks[user.Puuid].Result;

                            if (match == null
                                || match.Metadata?.MatchId == null)
                            {
                                Logger.LogWarning($"MatchJson is null or incorrect. PUUID: {user.Puuid}");
                                _tickFailed++;
                                continue;
                            }

                            // Skip sending a match if it's too old. If we miss a few matches and the user hasn't played in a while,
                            // other user's mmr history might not have this match anymore.
                            // Not a system error, as there will be many users who haven't played in 3 days.
                            if (DateTime.TryParse(match.Metadata.Game_Start_Patched, out DateTime gameStartPatched)
                                && gameStartPatched < NowUtc.AddDays(-3))
                            {
                                continue;
                            }

                            IEnumerable<BaseValorantUser> usersInMatch = CheckValorantUsersInMatch(match, null);

                            foreach (BaseValorantUser userInMatch in usersInMatch)
                            {
                                if (user == null
                                    || match == null
                                    || MatchStatsExtension.MatchIdExistsForUser(match.Metadata.MatchId, userInMatch.UserInfo.Val_puuid)
                                    )
                                {
                                    continue;
                                }

                                MmrHistoryJson? mmrHistory = matchHistories.TryGetValue(userInMatch.Puuid, out MmrHistoryJson? value) ? value : userInMatch.GetMatchMMR(match.Metadata.MatchId);

                                if (CheckMatch(match, mmrHistory, userInMatch.UserInfo.Val_puuid, userMatchStats, out string errorMessage))
                                {
                                    Logger.LogInformation($"Match stats updated for {userInMatch.UserInfo.Val_username}#{userInMatch.UserInfo.Val_tagname}. Match ID: {match.Metadata.MatchId}, Match Date: {match.Metadata.Game_Start_Patched.Safe()}");
                                }
                                else
                                {
                                    Logger.LogWarning($"Match stats did not update for {userInMatch.UserInfo.Val_username}#{userInMatch.UserInfo.Val_tagname}.\n{errorMessage}");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.LogError(ex, $"Error: {ex.Message} - when updating user {user.UserInfo.Val_username}");
                            _tickFailed++;
                        }
                    }
                }
                catch (Exception e)
                {
                    // A stack trace per network error would push the log history out during an outage.
                    Exception cause = e is AggregateException aggregate ? aggregate.Flatten().InnerExceptions[0] : e;
                    bool network = cause is HttpRequestException or TaskCanceledException;
                    Logger.LogError(network ? null : e, $"Error: {e.Message} - in {nameof(UpdateMatchQueueUsers)}");
                    _tickFailed = _tickPolled;
                }
                finally
                {
                    foreach (string queueUser in queueUsers)
                    {
                        QueueUsers.Enqueue(queueUser);
                    }
                }
            }

            return true;
        }

        private bool CheckMatch(MatchJson? match, MmrHistoryJson? mmrHistory, string puuid, ConcurrentDictionary<string, BaseValorantMatch> userMatchStats, out string errorMessage)
        {
            errorMessage = string.Empty;

            // TODO: add logging to check match, or return a string out error message.
            if (match == null
                || match.Metadata?.Mode == null
                || string.IsNullOrEmpty(puuid)
                )
            {
                errorMessage = "Match or metadata is null";
                return false;
            }

            MatchPlayerJson? player = match.Players?.All_Players?.FirstOrDefault(x => x.Puuid == puuid);
            bool isComp = ModesExtension.ModeFromString(match.Metadata?.Mode ?? "") == Modes.Competitive;
            if (isComp
                && mmrHistory == null
                && (player?.CurrentTier ?? 0) != 0)
            {
                errorMessage = "Competitive game with a null mmr history and has a rank";
                return false;
            }

            MatchStats? matchStats = MatchStatsExtension.CreateFromJson(match, mmrHistory, puuid);

            if (matchStats == null)
            {
                errorMessage = "Failed to create MatchStats row";
                return false;
            }

            Matches? matches;
            if (MatchesExtension.MatchIdExists(matchStats.Match_id))
            {
                matches = MatchesExtension.GetRow(matchStats.Match_id);
            }
            else
            {
                matches = MatchesExtension.CreateFromJson(match);

                if (matches == null)
                {
                    errorMessage = "Failed to create Matches row";
                    return false;
                }
                MatchesExtension.InsertRow(matches);

                // A new competitive match should insert all of the puuids into ValorantPlayers and MatchPlayers
                // Heatmap data lives only in SQL Server. With it off, every insert would be logged as a failure.
                if (isComp && DbSettings.SqlServerEnabled)
                {
                    // Insert all users
                    InsertValorantUsersInMatch(match);
                    // Insert all events asynchronously
                    InsertMatchEventsAndPlayerLocations(match);
                }
            }

            if (matches == null)
            {
                errorMessage = "Failed to grab Matches row";
                return false;
            }

            // Check if the user is still in the program.
            BaseValorantUser? valorantUser = GetValorantUser(puuid);
            if (valorantUser == null)
            {
                errorMessage = "User is no longer associated. Reload user list.";
                return false;
            }

            userMatchStats.TryAdd(puuid, new BaseValorantMatch(matchStats, matches, valorantUser.UserInfo, Logger));
            MatchStatsExtension.InsertRow(matchStats);

            if (player?.Name != null && player?.Tag != null)
            {
                valorantUser.UpdateUser(player.Name, player.Tag);
            }

            return true;
        }

        #region Check Match - Helpers

        private IEnumerable<BaseValorantUser> CheckValorantUsersInMatch(MatchJson? match, HashSet<string>? updatedPuuids)
        {
            if (match == null)
            {
                return [];
            }

            List<BaseValorantUser> usersInMatch = new();
            if (updatedPuuids == null)
            {
                updatedPuuids = new();
            }

            foreach (MatchPlayerJson matchPlayer in match.Players?.All_Players ?? Array.Empty<MatchPlayerJson>())
            {

                if (matchPlayer == null
                    || matchPlayer.Puuid == null
                    || updatedPuuids.Contains(matchPlayer.Puuid)
                    || !ContainsValorantUser(matchPlayer.Puuid)
                    )
                {
                    continue;
                }

                BaseValorantUser? valorantUser = GetValorantUser(matchPlayer.Puuid);
                if (valorantUser == null)
                {
                    continue;
                }

                usersInMatch.Add(valorantUser);
            }

            return usersInMatch;
        }

        private void InsertValorantUsersInMatch(MatchJson? match)
        {
            if (match?.Players?.All_Players == null
                || match?.Metadata?.MatchId == null)
            {
                return;
            }

            string matchId = match.Metadata.MatchId;

            foreach (MatchPlayerJson matchPlayer in match.Players?.All_Players ?? [])
            {
                if (matchPlayer?.Puuid == null
                    || matchPlayer.Character == null)
                {
                    continue;
                }

                byte? team = matchPlayer.Team == null ? null : (byte)TeamExtension.TeamFromString(matchPlayer.Team);
                Agents agent = AgentsExtension.AgentFromString(matchPlayer.Character);

                try
                {
                    ValorantPlayersExtension.InsertRow(matchPlayer.Puuid);
                    MatchPlayersExtension.InsertRow(matchId, matchPlayer.Puuid, team, agent);
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, $"Failed to insert player row for puuid={matchPlayer.Puuid}. {ex.Message}");
                }
            }
        }

        private async Task InsertMatchEventsAndPlayerLocations(MatchJson? match)
        {
            await Task.Run(() =>
            {
                if (match?.Rounds == null || match?.Metadata?.MatchId == null)
                {
                    return;
                }

                string matchId = match.Metadata.MatchId;

                for (int i = 0; i < match.Rounds.Length; i++)
                {
                    MatchRoundsJson round = match.Rounds[i];

                    try
                    {
                        if (round.Bomb_Planted == true && round.Plant_Events?.Planted_By?.Puuid != null)
                        {
                            MatchRoundsPlantEventsJson plantEvent = round.Plant_Events;
                            if (MatchEventsExtension.InsertRow(matchId, i, EventType.Plant, plantEvent.Plant_Time_In_Round ?? 0, null, plantEvent.Planted_By.Puuid, null, out long plantEventIndex))
                            {
                                InsertPlayerLocations(plantEvent.Player_Locations_On_Plant, plantEventIndex);
                            }
                            else
                            {
                                Logger.LogWarning($"Failed to insert plant event row for match={match.Metadata?.MatchId ?? "unknown"} round={i}.");
                            }
                        }

                        if (round.Bomb_Defused == true && round.Defuse_Events?.Defused_By?.Puuid != null)
                        {
                            MatchRoundsDefuseEventsJson defuseEvent = round.Defuse_Events;
                            if (MatchEventsExtension.InsertRow(matchId, i, EventType.Defuse, defuseEvent.Defuse_Time_In_Round ?? 0, null, defuseEvent.Defused_By.Puuid, null, out long defuseEventIndex))
                            {
                                InsertPlayerLocations(defuseEvent.Player_Locations_On_Defuse, defuseEventIndex);
                            }
                            else
                            {
                                Logger.LogWarning($"Failed to insert defuse event row for match={match.Metadata?.MatchId ?? "unknown"} round={i}.");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError(ex, $"Failed to insert event row for match={match.Metadata?.MatchId ?? "unknown"} round={i}. {ex.Message}");
                    }

                    InsertKillEventsAndPlayerLocations(round.Player_Stats, i, matchId);
                }
            });

        }

        private void InsertKillEventsAndPlayerLocations(MatchRoundPlayerStatsJson[]? playerStats, int round, string matchId)
        {
            if (playerStats == null || playerStats.IsNullOrEmpty())
            {
                return;
            }

            foreach (MatchRoundPlayerStatsJson playerStat in playerStats)
            {
                if (playerStat.Kill_Events == null
                    || playerStat.Kill_Events.IsNullOrEmpty()
                    || playerStat.Player_Puuid == null)
                {
                    continue;
                }

                string puuid = playerStat.Player_Puuid;

                foreach (RoundKillEventsJson killEvent in playerStat.Kill_Events)
                {
                    if (killEvent.Kill_Time_In_Round == null)
                    {
                        continue;
                    }

                    if (killEvent.Player_Locations_On_kill != null
                        && killEvent.Victim_Puuid != null
                        && killEvent.Victim_Death_Location != null)
                    {
                        RoundPlayerLocationOnEventJson victimLocationEvent = new()
                        { 
                            Location = killEvent.Victim_Death_Location,
                            Player_Puuid = killEvent.Victim_Puuid,
                            View_Radians = null,
                        };

                        killEvent.Player_Locations_On_kill = [.. killEvent.Player_Locations_On_kill, victimLocationEvent];
                    }

                    try
                    {
                        if (MatchEventsExtension.InsertRow(matchId, round, EventType.Kill, (int)killEvent.Kill_Time_In_Round, killEvent.Kill_Time_In_Match, killEvent.Killer_Puuid, killEvent.Victim_Puuid, out long eventIndex))
                        {
                            InsertPlayerLocations(killEvent.Player_Locations_On_kill, eventIndex);
                        }
                        else
                        {
                            Logger.LogWarning($"Failed to insert kill events row for round={round} puuid={puuid}.");
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError(ex, $"Failed to insert kill events row for round={round} puuid={puuid}. {ex.Message}");
                    }
                }
            }
        }

        private void InsertPlayerLocations(RoundPlayerLocationOnEventJson[]? playerLocations, long eventIndex)
        {
            if (playerLocations == null || playerLocations.IsNullOrEmpty())
            {
                return;
            }

            foreach (RoundPlayerLocationOnEventJson playerLocation in playerLocations)
            {
                if (playerLocation.Player_Puuid == null
                    || playerLocation.Location?.X == null
                    || playerLocation.Location.Y == null)
                {
                    continue;
                }

                string puuid = playerLocation.Player_Puuid;
                int x = (int)playerLocation.Location.X;
                int y = (int)playerLocation.Location.Y;
                double? viewRadians = playerLocation.View_Radians;

                try
                {
                    PlayerLocationsExtension.InsertRow(eventIndex, puuid, x, y, viewRadians);
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, $"Failed to insert player locations row for eventId={eventIndex} puuid={puuid}. {ex.Message}");
                }
            }

        }

        private async Task<(Dictionary<string, Task<MatchJson?>>, Dictionary<string, MmrHistoryJson>)> GetQueueUsersMatchStats(IEnumerable<string> users)
        {
            Dictionary<string, Task<MatchJson?>> matchTasks = new();
            foreach (string userId in users)
            {
                BaseValorantUser? user = GetValorantUser(userId);
                if (user == null)
                {
                    continue;
                }

                // One user's thrown error must not fail the whole batch (#239); the caller treats null as a failed user.
                matchTasks.Add(user.Puuid, Task.Run(() =>
                {
                    try
                    {
                        return user.GetLastMatch();
                    }
                    catch (Exception ex)
                    {
                        // No stack trace for network errors (as in the outer catch): up to 15 per tick would flood the log during an outage.
                        Exception cause = ex is AggregateException aggregate ? aggregate.Flatten().InnerExceptions[0] : ex;
                        bool network = cause is HttpRequestException or TaskCanceledException;
                        Logger.LogError(network ? null : ex, $"Failed to get the last match for PUUID: {user.Puuid}. {ex.Message}");
                        return null;
                    }
                }));
            }

            await Task.WhenAll(matchTasks.Values.ToArray());
            return (matchTasks, new Dictionary<string, MmrHistoryJson>());
        }

        #region Check Matches - Helpers Discord Message

        /// <summary>
        /// Sends one recap embed for a match to a channel. Handles one or many tracked users: each user gets a player field.
        /// Thumbnail is the agent for a single user and the map for several.
        /// </summary>
        private async Task SendMatchRecap(List<BaseValorantMatch> baseValorantMatches, ulong channelId)
        {
            if (baseValorantMatches == null || baseValorantMatches.Count == 0)
            {
                Logger.LogWarning($"{nameof(SendScheduledMessage)}: Match list is null or empty, stopping send.");
                return;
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

                SetUpPlayerField(embed, match.MatchStats, match.Matches, match.UserInfo);
            }

            SetUpMatchInfo(embed, setupMatchStats, setupMatches);

            await _notifier.SendEmbedAsync(channelId, userUpdated, embed);

            Logger.LogInformation(isSingleUser
                ? $"{nameof(SendScheduledMessage)}: Successfully sending user data for {baseValorantMatches[0].UserInfo.Val_username}#{baseValorantMatches[0].UserInfo.Val_tagname}"
                : $"{nameof(SendScheduledMessage)}: Successfully sending users data for match id {setupMatches.Match_Id}");
        }

        private static void SetUpPlayerField(EmbedBuilder embed, MatchStats stats, Matches matches, ValorantUsers userInfo)
        {
            double legshots = 100.0 - (stats.Headshots + stats.Bodyshots);
            EmbedFieldBuilder embedField = new()
            {
                Name = $"{AgentsExtension.AgentFromString(stats.Character).Id()} {userInfo.Val_username} | {((RankEmojis)(stats.Current_Tier ?? 0)).Id()}" +
                $"{(stats.MVP ? $" {MemeEmojisEnum.Sparkles.Id()}" : "")}" +
                $"{(legshots >= ValorantConstants.LEGSHOT_THRESHOLD_PERCENT && legshots != 100.0 ? $" {MemeEmojisEnum.ToeShooter.Id()}" : "")}",
                Value = $"Combat Score: {stats.Score / matches.Rounds_Played}, K/D/A: {stats.Kills}/{stats.Deaths}/{stats.Assists}\nHeadshot: {stats.Headshots:0.00}%, RR: {stats.Rr_change}"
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

        #endregion Check Matches - Helpers Discord Message

        #endregion Check Matches - Helpers

        #endregion Check Matches

        #region Check users

        /// <summary>
        /// Updates and send a message to all valorant users if their currentTier changed.
        /// TODO: refactor this to use the setupReport function.
        /// </summary>
        /// <param name="matches"></param>
        /// <param name="channel"></param>
        public async Task<bool> UpdateCurrentTierAllUsers(ConcurrentBag<BaseValorantMatch> matches)
        {
            if (matches == null || matches.IsEmpty)
            {
                return false;
            }

            foreach (BaseValorantMatch match in matches)
            {
                BaseValorantUser? valorantUser = GetValorantUser(match.UserInfo.Val_puuid);
                if (valorantUser == null)
                {
                    Logger.LogError($"{nameof(UpdateCurrentTierAllUsers)}: Could not find Valorant User {match.UserInfo.Val_username}#{match.UserInfo.Val_tagname}");
                    continue;
                }

                Logger.LogInformation($"{nameof(UpdateCurrentTierAllUsers)}: Valorant user {valorantUser.UserInfo.Val_username}#{valorantUser.UserInfo.Val_tagname} current tier = {valorantUser.CurrentTier ?? 0}, new tier = {match.MatchStats.New_Tier ?? 0}");

                if (valorantUser.UpdateCurrentTier(match.MatchStats, match.Matches, out int previousTier))
                {
                    int currentTier = valorantUser.CurrentTier ?? 0;
                    EpisodeActInfos? currentAct = EpisodeActExtension.GetEpisodeActInfosForDate(NowUtc);
                    if (currentAct == null)
                    {
                        Logger.LogWarning($"{nameof(UpdateCurrentTierAllUsers)}: no act in the table for {NowUtc:O}; add the new year's acts to EpisodeActInfos.cs");
                    }
                    IEnumerable<BaseValorantMatch> seasonMatchStats = currentAct == null ? Enumerable.Empty<BaseValorantMatch>() : valorantUser.GetBaseValorantMatchBySeason(currentAct);
                    IEnumerable<BaseValorantMatch> seasonMatchStatsPreviousTier = seasonMatchStats.Where(x => x.MatchStats.Current_Tier?.Equals((byte)previousTier) ?? false);

                    string userUpdated = $"<@{match.UserInfo.Disc_id}>";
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
                        .GroupBy(match => match.MatchStats.Character) // Group matches by agent
                        .OrderByDescending(group => group.Count()) // Order groups by count in descending order
                        .FirstOrDefault()?.Key ?? "";
                    string kda = $"{kills}/{deaths}/{assists}";
                    // DefaultIfEmpty: no matches at the old tier in the current act (just after an act change, or no act in the table) must not throw.
                    double averageHeadshots = seasonMatchStatsPreviousTier.Select(x => (double)x.MatchStats.Headshots).DefaultIfEmpty(0).Average();
                    double averageBodyshots = seasonMatchStatsPreviousTier.Select(x => (double)x.MatchStats.Bodyshots).DefaultIfEmpty(0).Average();
                    double averageLegshots = 100.0 - (averageHeadshots + averageBodyshots);
                    string clown = previousTier > currentTier ? $" {MemeEmojisEnum.Clown.Id()}" : $" {MemeEmojisEnum.Sunglasses.Id()}";
                    string toeShooter = averageLegshots >= ValorantConstants.LEGSHOT_THRESHOLD_PERCENT && averageLegshots != 100.0 ? $" {MemeEmojisEnum.ToeShooter.Id()}" : "";

                    Logger.LogInformation($@"{nameof(UpdateCurrentTierAllUsers)}: {match.UserInfo.Val_username}#{match.UserInfo.Val_tagname}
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
                        .WithTitle($"{match.UserInfo.Val_username}#{match.UserInfo.Val_tagname}{clown}{toeShooter}")
                        .WithDescription($"{((RankEmojis)previousTier).Id()} {arrowIcon} {((RankEmojis)(valorantUser.CurrentTier ?? 0)).Id()}")
                        .AddField($"{((RankEmojis)previousTier).ToDescriptionString()} Competitive Stats", $"Matches: {numberOfMatchesAtPreviousTier} | Minutes: {numberOfMinutesAtPreviousTier}\nK/D/A: {kda}\nHeadshot: {averageHeadshots:0.##}% | Bodyshot: {averageBodyshots:0.##}%");

                    HashSet<ulong> channelIds = valorantUser.ChannelIds ?? [];
                    foreach (ulong channelId in channelIds)
                    {
                        await _notifier.SendEmbedAsync(channelId, userUpdated, embed);
                    }
                }
            }

            return true;
        }

        #endregion Check users

        #region Daily Check

        /// <summary>
        /// Daily timer function.
        /// </summary>
        /// <param name="state"></param>
        public async void SendDailyCheckTimer(object? state)
        {
            Logger.LogInformation($"Starting {nameof(SendDailyCheckTimer)}");
            try
            {
                await RunDailyCheckAsync();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Error: {nameof(SendDailyCheckTimer)} - {ex.Message}");
            }
        }

        /// <summary>
        /// Runs the daily job on demand (no timer involved). Exceptions propagate, unlike the timer wrapper.
        /// Used by tests.
        /// </summary>
        internal async Task RunDailyCheckAsync()
        {
            EpisodeActInfos? episodeActInfos = EpisodeActExtension.GetEpisodeActInfosForEndDate(NowUtc);
            if (episodeActInfos == null)
            {
                await SendDailyReport();
            }
            else
            {
                await SendEpisodeActInfoReport(episodeActInfos);
            }

            await UpdateDiscordBotConfig();
            CleanUpMatchEvents();
            Interlocked.Exchange(ref _dailyLastSuccessUnix, _timeProvider.GetUtcNow().ToUnixTimeSeconds());
        }

        private async Task SendDailyReport()
        {
            DateTime nowUTC = NowUtc;
            DateTime endDateUTC = new(nowUTC.Year, nowUTC.Month, nowUTC.Day, 11, 0, 0, DateTimeKind.Utc);
            DateTime startDateUTC = endDateUTC.AddDays(-1).AddSeconds(1);

            Logger.LogInformation($"Starting {nameof(SendDailyReport)}: {startDateUTC} - {endDateUTC} UTC");

            Dictionary<string, (int, EmbedFieldBuilder)> embedFieldBuildersPuuid = SetupReport(startDateUTC, endDateUTC);

            await SendReport("Daily Report Summary", "Let's see who played today..", embedFieldBuildersPuuid);
        }

        private async Task SendEpisodeActInfoReport(EpisodeActInfos episodeActInfos)
        {
            Logger.LogInformation($"Starting {nameof(SendEpisodeActInfoReport)}: {episodeActInfos}");

            Dictionary<string, (int, EmbedFieldBuilder)> embedFieldBuildersPuuid = SetupReport(episodeActInfos.StartDate, episodeActInfos.EndDate);

            await SendReport($"{episodeActInfos} Report Summary", "Congratulations on another Episode/Act finished!\nGood luck on the next split!", embedFieldBuildersPuuid);
        }

        /// <summary>
        /// Set up report fields for every user in a specified time period
        /// </summary>
        /// <param name="startDateUTC"></param>
        /// <param name="endDateUTC"></param>
        /// <returns>A dictionary of puuid, (rr change, embed field). RR change added for sorting.</returns>
        private Dictionary<string, (int, EmbedFieldBuilder)> SetupReport(DateTime startDateUTC, DateTime endDateUTC)
        {
            IEnumerable<string> userPuuids = Users.Keys;
            Dictionary<string, (int, EmbedFieldBuilder)> embedFieldBuildersPuuid = [];

            foreach (string puuid in userPuuids)
            {
                BaseValorantUser? user = GetValorantUser(puuid);
                if (user == null)
                {
                    continue;
                }

                IEnumerable<BaseValorantMatch> seasonMatchStats = user.GetBaseValorantMatch(startDateUTC, endDateUTC, true);
                if (seasonMatchStats.IsNullOrEmpty())
                {
                    continue;
                }

                IEnumerable<BaseValorantMatch> sortedSeasonMatchStats = seasonMatchStats
                    .OrderBy(matchStat => matchStat.Matches.Game_Start_Patched_UTC == null)
                    .ThenBy(matchStat => matchStat.Matches.Game_Start_Patched_UTC);

                // Field properties
                int startingTier = sortedSeasonMatchStats.FirstOrDefault(x => (x.MatchStats.Current_Tier ?? 0) != 0)?.MatchStats.Current_Tier ?? 0;
                int endTier = sortedSeasonMatchStats.LastOrDefault(x => (x.MatchStats.New_Tier ?? 0) != 0)?.MatchStats?.New_Tier ?? 0;
                int rrChange = sortedSeasonMatchStats.Sum(x => x.MatchStats.Rr_change);
                int kills = sortedSeasonMatchStats.Sum(x => x.MatchStats.Kills);
                int deaths = sortedSeasonMatchStats.Sum(x => x.MatchStats.Deaths);
                int assists = sortedSeasonMatchStats.Sum(x => x.MatchStats.Assists);
                int aces = sortedSeasonMatchStats.Sum(x => x.MatchStats.Aces);
                int numMatches = sortedSeasonMatchStats.Count();
                int numMinutes = (int)Math.Floor(TimeSpan.FromSeconds(sortedSeasonMatchStats.Sum(x => x.Matches.Game_Length)).TotalMinutes);
                string mostSelectedAgent = sortedSeasonMatchStats
                        .GroupBy(match => match.MatchStats.Character) // Group matches by agent
                        .OrderByDescending(group => group.Count()) // Order groups by count in descending order
                        .FirstOrDefault()?.Key ?? string.Empty;
                string kda = $"{kills}/{deaths}/{assists}";
                double averageHeadshots = sortedSeasonMatchStats.Average(x => x.MatchStats.Headshots);
                double averageBodyshots = sortedSeasonMatchStats.Average(x => x.MatchStats.Bodyshots);
                double averageLegshots = 100.0 - (averageHeadshots + averageBodyshots);
                string touchGrass = numMinutes / (endDateUTC - startDateUTC).TotalMinutes * 100 > ValorantConstants.TOUCH_GRASS_THRESHOLD_PERCENT ? $" {MemeEmojisEnum.TouchGrass.Id()}" : string.Empty;
                string toeShooter = averageLegshots >= ValorantConstants.LEGSHOT_THRESHOLD_PERCENT && averageLegshots != 100.0 ? $" {MemeEmojisEnum.ToeShooter.Id()}" : string.Empty;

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
                    $" {((RankEmojis)startingTier).Id()} {MemeEmojisEnum.ArrowRight.Id()} {((RankEmojis)endTier).Id()}" +
                    $" {(rrChange >= 0 ? "+" : string.Empty)}{rrChange} RR",
                    Value = $"Matches: {numMatches} | Minutes: {numMinutes} | Aces: {aces}" +
                    $"\nK/D/A: {kda} | Most Played: {AgentsExtension.AgentFromString(mostSelectedAgent).Id()}" +
                    $"\nHeadshot: {averageHeadshots:0.##}% | Bodyshot: {averageBodyshots:0.##}%"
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
        private async Task SendReport(string title, string description, Dictionary<string, (int, EmbedFieldBuilder)> embedFieldBuildersPuuid)
        {
            HashSet<ulong> channelsToSend = [];
            embedFieldBuildersPuuid.Keys.ToList().ForEach(x => channelsToSend.UnionWith(GetValorantUser(x)?.ChannelIds ?? Enumerable.Empty<ulong>()));

            foreach (ulong channelId in channelsToSend)
            {
                try
                {
                    List<EmbedFieldBuilder> fieldByChannels = embedFieldBuildersPuuid
                    .Where(x => GetValorantUser(x.Key)?.IsInChannel(channelId) ?? false)
                    .OrderByDescending(x => x.Value.Item1)
                    .Select(x => x.Value.Item2)
                    .ToList();

                    foreach (EmbedBuilder page in BuildReportPages(title, description, fieldByChannels))
                    {
                        await _notifier.SendEmbedAsync(channelId, null, page);
                    }
                }
                catch (Exception ex)
                {
                    _sendFailures.Add(1, new KeyValuePair<string, object?>("kind", "daily"));
                    Logger.LogError(ex, $"Daily report error for channel {channelId}: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Update discord config.
        /// This should contain any statuses of the bot that are variable.
        /// </summary>
        /// <returns></returns>
        public async Task UpdateDiscordBotConfig()
        {
            int serverCount = _notifier.GuildCount;
            int matchesFound = MatchStatsExtension.MatchTotalCount();
            await _notifier.SetStatusAsync($"Matches Found {matchesFound} | {serverCount} Server{(serverCount == 1 ? string.Empty : "s")}");
        }

        /// <summary>
        /// Delete MatchEvents rows older than 90 days
        /// </summary>
        /// <returns></returns>
        public void CleanUpMatchEvents()
        {
            MatchEventsExtension.DeleteRows(90);
        }

        #endregion Daily Check

        #region Timer Utils

        // A dedicated thread, not a Timer: timer callbacks need the thread pool, which a hang can exhaust.
        private void WatchPolling(TimeSpan stallLimit, Action onStall)
        {
            while (!_watchdogStop.Wait(stallLimit / 10))
            {
                if (Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastTickFinished)) < stallLimit)
                {
                    continue;
                }

                onStall();
                return;
            }
        }

        // A non-zero exit makes systemd restart the bot (deploy/valorantapp.service: Restart=on-failure).
        private void ExitForRestart()
        {
            if (Debugger.IsAttached)
            {
                return; // paused at a breakpoint is not a hang
            }

            // Bounded: the log drive may be what hung, and that must not block the exit.
            Thread log = new(() =>
            {
                Logger.LogError($"Poll watchdog: no poll tick finished in {DefaultStallLimit.TotalMinutes:0} minutes. Exiting.");
                Serilog.Log.CloseAndFlush();
            }) { IsBackground = true };
            log.Start();
            log.Join(TimeSpan.FromSeconds(10));
            Environment.Exit(1);
        }

        private void StopScheduledMessageTimer()
        {
            lock (SendMessageTimerLock)
            {
                ScheduledMessageTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        private void StartScheduledMessageTimer()
        {
            lock (SendMessageTimerLock)
            {
                ScheduledMessageTimer?.Change(_pollInterval, _pollInterval);
            }
        }

        /// <summary>
        /// Stops and releases both timers (production never calls this; tests and the DI container do). A poll tick
        /// already running finishes, and its re-arm becomes a no-op. <see cref="Start"/> does nothing afterwards.
        /// </summary>
        public void Dispose()
        {
            lock (SendMessageTimerLock)
            {
                _disposed = true;
                _watchdogStop.Set();
                Meter.Dispose();
                ScheduledMessageTimer?.Dispose();
                ScheduledMessageTimer = null;
                DailyCheckTimer?.Dispose();
                DailyCheckTimer = null;
            }

            GC.SuppressFinalize(this);
        }

        #endregion Timer Utils

        #endregion
    }
}
