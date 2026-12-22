using Discord;
using Discord.WebSocket;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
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

        private readonly IHenrikApi _henrikApi;
        private readonly IDiscordNotifier _notifier;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<BaseValorantProgram> Logger;
        private readonly bool _outboxEnabled;
        private readonly OutboxDispatcher _outboxDispatcher;

        /// <summary>Current UTC time from the injected clock (the system clock in production).</summary>
        private DateTime NowUtc => _timeProvider.GetUtcNow().UtcDateTime;

        // Scraped at /metrics (#176). No names, PUUIDs or channel IDs in labels.
        internal Meter Meter { get; } = new("ValorantApp");
        private readonly Histogram<double> _tickDuration, _recapDelay;
        private readonly Counter<long> _matchesFound, _pollFailures, _sendFailures, _outboxSends;
        private Action? _touchExternalCounters;

        [ActivatorUtilitiesConstructor]
        public BaseValorantProgram(IDiscordNotifier notifier, IHenrikApi henrikApi, ILogger<BaseValorantProgram> logger, TimeProvider? timeProvider = null)
            : this(notifier, henrikApi, logger, timeProvider, AppConfig.Current.OutboxEnabled)
        {
        }

        internal BaseValorantProgram(IDiscordNotifier notifier, IHenrikApi henrikApi, ILogger<BaseValorantProgram> logger, TimeProvider? timeProvider, bool outboxEnabled)
        {
            Users = new();
            _henrikApi = henrikApi;
            _notifier = notifier;
            _timeProvider = timeProvider ?? TimeProvider.System;
            Logger = logger;
            _outboxEnabled = outboxEnabled;
            _tickDuration = Meter.CreateHistogram<double>("poll.tick.duration", "s");
            _recapDelay = Meter.CreateHistogram<double>("match.recap.delay", "s");
            _matchesFound = Meter.CreateCounter<long>("matches.found");
            _pollFailures = Meter.CreateCounter<long>("poll.player.failures");
            _sendFailures = Meter.CreateCounter<long>("discord.send.failures");
            _outboxSends = Meter.CreateCounter<long>("outbox.sends");
            _outboxDispatcher = new OutboxDispatcher(_notifier, Logger, _timeProvider, _outboxSends, recapDelayHistogram: _recapDelay);

            // Read on the scrape thread, so it keeps rising while the poller is hung.
            Meter.CreateObservableGauge("poll.seconds.since.last.tick", () =>
            {
                long last = Interlocked.Read(ref _lastTickFinished);
                return last == 0 ? 0 : Stopwatch.GetElapsedTime(last).TotalSeconds;
            });
            Meter.CreateObservableGauge("players.tracked", () => Users.Count);
            _dailyLastSuccessUnix = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
            Meter.CreateObservableGauge("daily.report.last.success.timestamp", () => Interlocked.Read(ref _dailyLastSuccessUnix));
            _lastMatchFoundUnix = MatchesExtension.GetLatestMatchEndUnix() ?? 0;
            Meter.CreateObservableGauge("match.last.found.timestamp", () =>
            {
                long v = Interlocked.Read(ref _lastMatchFoundUnix);
                return v > 0 ? new[] { new Measurement<long>(v) } : Array.Empty<Measurement<long>>();
            });
            Meter.CreateObservableGauge("db.size.bytes", () => GetDatabaseSizeBytes(DbSettings.Sqlite), "bytes");
            if (_outboxEnabled)
            {
                Meter.CreateObservableGauge("outbox.pending.count", () => GetPendingStatsCached().PendingCount);
                Meter.CreateObservableGauge("outbox.pending.oldest.age", () => GetPendingStatsCached().OldestPendingAgeSeconds, "s");
            }
            ReloadUsers();
        }

        /// <summary>
        /// Starts the poll, daily and outbox loops. Called once from <c>ValorantApp.RunBotAsync</c>; the constructor does not
        /// start them, so tests can build the program and drive ticks themselves. Safe to call more than once.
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
                CancellationToken stopping = _stopping.Token;
                TimeSpan untilDaily = TimerUtils.TimeSpanUntilUTC(11, 0, 0, NowUtc);
                // Task.Run: with a zero delay the first tick would otherwise run inside this lock.
                ScheduledMessageTimer = Task.Run(() => PollLoopAsync(pollInitialDelay ?? DefaultPollInitialDelay, stopping));
                DailyCheckTimer = Task.Run(() => DailyLoopAsync(untilDaily, stopping));
                if (_outboxEnabled)
                {
                    OutboxDispatcherTimer = Task.Run(() => OutboxLoopAsync(stopping));
                }

                _lastTickFinished = Stopwatch.GetTimestamp();
                new Thread(() => WatchPolling(stallLimit ?? DefaultStallLimit, onStall ?? ExitForRestart)) { IsBackground = true, Name = "PollWatchdog" }.Start();
            }
        }

        #region Globals

        private ConcurrentDictionary<string, BaseValorantUser> Users { get; set; }

        private const int UsersPerTick = 15;

        internal Action<IEnumerable<string>, DateTime, DateTime> PersistPollCursor = ValorantUsersExtension.UpdatePollCursor;

        private static readonly SemaphoreSlim QueueUsersLock = new(1, 1);

        private static readonly TimeSpan DefaultPollInitialDelay = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMinutes(0.5);
        private TimeSpan _pollInterval = DefaultPollInterval;

        // Cancelled on shutdown. Never disposed: a loop may still be reading its token, and it holds no timer.
        private readonly CancellationTokenSource _stopping = new();
        private Task? ScheduledMessageTimer, DailyCheckTimer, OutboxDispatcherTimer;
        private readonly object SendMessageTimerLock = new();

        private sealed record PendingStatsSnapshot(long MutationVersion, DateTime NowUtc, long StopwatchTicks, long PendingCount, double OldestPendingAgeSeconds);
        private PendingStatsSnapshot? _pendingStatsCache;
        private readonly object _pendingStatsLock = new();

        private PendingStatsSnapshot GetPendingStatsCached()
        {
            DateTime now = NowUtc;
            long version = OutboxExtension.MutationVersion;
            lock (_pendingStatsLock)
            {
                PendingStatsSnapshot? cached = _pendingStatsCache;
                if (cached != null
                    && cached.MutationVersion == version
                    && (cached.NowUtc == now || ((now - cached.NowUtc).Duration() < TimeSpan.FromMilliseconds(200) && Stopwatch.GetElapsedTime(cached.StopwatchTicks) < TimeSpan.FromMilliseconds(200))))
                {
                    return cached;
                }

                (long count, double oldestAge) = OutboxExtension.GetPendingStats(now);
                PendingStatsSnapshot fresh = new(version, now, Stopwatch.GetTimestamp(), count, oldestAge);
                _pendingStatsCache = fresh;
                return fresh;
            }
        }
        private static readonly TimeSpan DefaultOutboxPollInterval = TimeSpan.FromSeconds(5);

        private bool _disposed;

        // Counts for the "Poll tick finished" line. Ticks never overlap, so plain fields are enough.
        private int _tickPolled, _tickMatches, _tickFailed;

        private static readonly TimeSpan DefaultStallLimit = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan HealthStallLimit = TimeSpan.FromMinutes(15);
        private long _lastTickFinished;
        // Starts at construction so an alert on its age can't fire before the first run after a restart (#235).
        private long _dailyLastSuccessUnix;
        private long _lastMatchFoundUnix;
        private readonly ManualResetEventSlim _watchdogStop = new();

        internal static long GetDatabaseSizeBytes(string connectionString)
        {
            try
            {
                string dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
                if (string.IsNullOrWhiteSpace(dataSource) || dataSource == ":memory:")
                {
                    return 0;
                }

                long total = 0;
                foreach (string path in new[] { dataSource, dataSource + "-wal" })
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            total += new FileInfo(path).Length;
                        }
                    }
                    catch
                    {
                        // Ignore transient file access issues (e.g., WAL checkpointed mid-check).
                    }
                }

                return total;
            }
            catch
            {
                return 0;
            }
        }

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

                    Users.TryAdd(user.Val_puuid, new BaseValorantUser(user, _henrikApi, Logger));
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

                Users.TryAdd(valorantUser.Val_puuid, new BaseValorantUser(valorantUser, _henrikApi, Logger));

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

        public async Task<bool> DeleteUser(string puuid)
        {
            BaseValorantUser? valorantUser = GetValorantUser(puuid);
            if (valorantUser == null)
            {
                return false;
            }

            valorantUser.DeleteUser();
            await ReloadFromDB();
            return true;
        }

        #endregion Delete users

        #region Reloads

        public async Task ReloadFromDB()
        {
            ReloadUsers();
            // Keep lock ordering with ReloadUsers() so callers wait for an in-flight tick to finish.
            await QueueUsersLock.WaitAsync();
            QueueUsersLock.Release();
        }

        private void ReloadUsers()
        {
            Users.Clear();
            CreateAllUsers();
        }

        #endregion

        #region Check matches

        private async Task PollLoopAsync(TimeSpan initialDelay, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(initialDelay, cancellationToken);
                while (true)
                {
                    await SendScheduledMessageTimer(cancellationToken);
                    // Not a PeriodicTimer: the interval runs from the end of a tick, so a slow tick doesn't bunch up HenrikDev calls.
                    await Task.Delay(_pollInterval, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutting down.
            }
        }

        private async Task SendScheduledMessageTimer(CancellationToken cancellationToken)
        {
            try
            {
                await SendScheduledMessage(cancellationToken);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Error: {nameof(SendScheduledMessageTimer)} - {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _lastTickFinished, Stopwatch.GetTimestamp());
            }
        }

        /// <summary>
        /// Runs one poll tick on demand (no timer involved). Exceptions propagate, unlike the timer wrapper.
        /// Used by tests.
        /// </summary>
        internal Task RunPollTickAsync(CancellationToken cancellationToken = default) => SendScheduledMessage(cancellationToken);

        internal void SetCounterTouchCallback(Action callback) => _touchExternalCounters = callback;

        internal void TouchCounters()
        {
            _matchesFound.Add(0);
            _pollFailures.Add(0);
            TouchPeriodicCounters();
        }

        private void TouchPeriodicCounters()
        {
            // Zero, so the series exists before the first failure, and stays alive past MetricsExpireAfter (1 day).
            _sendFailures.Add(0, new KeyValuePair<string, object?>("kind", "recap"));
            _sendFailures.Add(0, new KeyValuePair<string, object?>("kind", "daily"));
            if (_outboxEnabled)
            {
                _outboxSends.Add(0, new KeyValuePair<string, object?>("outcome", "sent"));
                _outboxSends.Add(0, new KeyValuePair<string, object?>("outcome", "retry"));
                _outboxSends.Add(0, new KeyValuePair<string, object?>("outcome", "dead"));
            }

            _touchExternalCounters?.Invoke();
        }

        private async Task SendScheduledMessage(CancellationToken cancellationToken)
        {
            long started = Stopwatch.GetTimestamp();
            _tickPolled = _tickMatches = _tickFailed = 0;
            bool aborted = false;
            try
            {
                await SendNewMatches(cancellationToken);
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
                TouchPeriodicCounters();
                // The digest counts ticks by this line (tools/digest/digest.py).
                Logger.LogInformation($"Poll tick finished in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0}s: {_tickPolled} players polled, {_tickMatches} new matches, {_tickFailed} failed.{(aborted ? " Aborted." : "")}");
            }
        }

        private async Task SendNewMatches(CancellationToken cancellationToken)
        {
            // The token stops here: these matches are already stored, so a recap not posted now would never be.
            ConcurrentDictionary<string, BaseValorantMatch> usersMatchStats = await UpdateMatchQueueUsers(cancellationToken);

            if (usersMatchStats.IsEmpty)
            {
                return;
            }

            // Oldest first, so recaps post in order and the newest match sets the final tier.
            List<BaseValorantMatch> found = usersMatchStats.Values.OrderBy(x => x.Matches.Game_Start).ToList();
            List<string> matchIds = found.Select(x => x.Matches.Match_Id).Distinct().ToList();
            _tickMatches = matchIds.Count;
            long? maxFoundEndUnix = found
                .Where(m => m.Matches.Game_Start.HasValue)
                .Select(m => (long?)(m.Matches.Game_Start!.Value + m.Matches.Game_Length))
                .Max();
            if (maxFoundEndUnix is long endUnix)
            {
                long current;
                do
                {
                    current = Interlocked.Read(ref _lastMatchFoundUnix);
                    if (endUnix <= current)
                    {
                        break;
                    }
                }
                while (Interlocked.CompareExchange(ref _lastMatchFoundUnix, endUnix, current) != current);
            }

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
                        if (_outboxEnabled)
                        {
                            EnqueueMatchRecap(sortedByMatchAndChannel, channelId);
                        }
                        else
                        {
                            await SendMatchRecap(sortedByMatchAndChannel, channelId);
                        }
                    }
                    catch (Exception ex)
                    {
                        _sendFailures.Add(1, new KeyValuePair<string, object?>("kind", "recap"));
                        // One failing channel must not drop the other recaps or the tier update. The match is already stored, so this recap is not retried (#193).
                        Logger.LogError(ex, $"{nameof(SendMatchRecap)}: Failed to send recap for match id {matchid} to channel {channelId} (Discord code {(ex as Discord.Net.HttpException)?.DiscordCode}). {ex.Message}");
                    }
                }
            }

            await UpdateCurrentTierAllUsers(found);

            return;
        }

        /// <summary>
        /// Polls the next batch and stores its new matches. Returns the stored matches, also when cancelled part way.
        /// </summary>
        public async Task<ConcurrentDictionary<string, BaseValorantMatch>> UpdateMatchQueueUsers(CancellationToken cancellationToken = default)
        {
            ConcurrentDictionary<string, BaseValorantMatch> userMatchStats = new();
            await QueueUsersLock.WaitAsync();
            try
            {
                if (Users.IsNullOrEmpty())
                {
                    return userMatchStats;
                }

                List<string> queueUsers = ValorantUsersExtension.GetNextUsersToPoll(UsersPerTick)
                    .Select(u => u.Val_puuid)
                    .ToList();
                if (queueUsers.IsNullOrEmpty())
                {
                    return userMatchStats;
                }

                _tickPolled = queueUsers.Count;

                try
                {
                    Dictionary<string, Task<MatchJson?>> matchTasks = await GetQueueUsersMatchStats(queueUsers, cancellationToken);
                    // TODO: this will skip a users match if they have multiple entries
                    // an example of multiple entries - restarts app, 3 games have passed with different users.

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
                            MatchJson? match = await matchTasks[user.Puuid];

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

                                MmrHistoryJson? mmrHistory = await userInMatch.GetMatchMMR(match.Metadata.MatchId, cancellationToken);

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
                        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                        {
                            Logger.LogError(ex, $"Error: {ex.Message} - when updating user {user.UserInfo.Val_username}");
                            _tickFailed++;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Shutting down. Matches stored so far are still returned, so their recaps go out.
                }
                catch (Exception e)
                {
                    // A stack trace per network error would push the log history out during an outage.
                    bool network = e is HttpRequestException or TaskCanceledException;
                    Logger.LogError(network ? null : e, $"Error: {e.Message} - in {nameof(UpdateMatchQueueUsers)}");
                    _tickFailed = _tickPolled;
                }
                finally
                {
                    try
                    {
                        // A cancelled batch keeps its place, so the next start polls it first.
                        if (!cancellationToken.IsCancellationRequested)
                        {
                            DateTime now = NowUtc;
                            int activeUsers = ValorantUsersExtension.GetActiveUserCount();
                            int cycles = Math.Max(1, (int)Math.Ceiling(activeUsers / (double)UsersPerTick));
                            DateTime nextPollAt = now + TimeSpan.FromTicks(DefaultPollInterval.Ticks * cycles);
                            PersistPollCursor(queueUsers, now, nextPollAt);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Matches already saved in CheckMatch must still be posted to Discord even if cursor persistence fails.
                        Logger.LogError(ex, $"Error: {ex.Message} - updating poll cursor in {nameof(UpdateMatchQueueUsers)}");
                    }
                }
            }
            finally
            {
                QueueUsersLock.Release();
            }

            return userMatchStats;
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

            // Per player and match: one tick can find two new matches for a player (#287).
            userMatchStats.TryAdd($"{puuid}:{matches.Match_Id}", new BaseValorantMatch(matchStats, matches, valorantUser.UserInfo, Logger));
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

        private async Task<Dictionary<string, Task<MatchJson?>>> GetQueueUsersMatchStats(IEnumerable<string> users, CancellationToken cancellationToken)
        {
            Dictionary<string, Task<MatchJson?>> matchTasks = new();
            foreach (string userId in users)
            {
                BaseValorantUser? user = GetValorantUser(userId);
                if (user == null)
                {
                    continue;
                }

                matchTasks.Add(user.Puuid, GetLastMatchOrNull(user, cancellationToken));
            }

            await Task.WhenAll(matchTasks.Values);
            return matchTasks;
        }

        // One user's thrown error must not fail the whole batch (#239); the caller treats null as a failed user.
        private async Task<MatchJson?> GetLastMatchOrNull(BaseValorantUser user, CancellationToken cancellationToken)
        {
            try
            {
                return await user.GetLastMatch(cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // No stack trace for network errors (as in the caller's catch): up to 15 per tick would flood the log during an outage.
                bool network = ex is HttpRequestException or TaskCanceledException;
                Logger.LogError(network ? null : ex, $"Failed to get the last match for PUUID: {user.Puuid}. {ex.Message}");
                return null;
            }
        }

        #region Check Matches - Helpers Discord Message

        private static string ComputePlayersHash(IEnumerable<string> puuids)
        {
            string joined = string.Join(",", puuids.OrderBy(p => p, StringComparer.Ordinal));
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }

        private void EnqueueMatchRecap(List<BaseValorantMatch> baseValorantMatches, ulong channelId)
        {
            (string userUpdated, EmbedBuilder embed, string matchId, long? matchEndUnix)? built = BuildMatchRecapEmbed(baseValorantMatches);
            if (built == null)
            {
                return;
            }

            string playersHash = ComputePlayersHash(baseValorantMatches.Select(m => m.UserInfo.Val_puuid));
            string nowIso = OutboxExtension.FormatUtc(NowUtc);
            OutboxEmbedPayload payload = OutboxEmbedPayload.FromEmbedBuilder(built.Value.userUpdated, built.Value.embed);
            payload.MatchEndUnix = built.Value.matchEndUnix;
            Outbox row = new(
                kind: Outbox.KindMatchRecap,
                target_channel_id: channelId,
                payload_json: payload.ToJson(),
                dedupe_key: $"{Outbox.KindMatchRecap}:{built.Value.matchId}:{playersHash}:{channelId}",
                status: Outbox.StatusPending,
                attempts: 0,
                next_attempt_at: nowIso,
                last_error: null,
                created_at: nowIso,
                sent_at: null);
            OutboxExtension.InsertRow(row);
        }

        private (string userUpdated, EmbedBuilder embed, string matchId, long? matchEndUnix)? BuildMatchRecapEmbed(List<BaseValorantMatch> baseValorantMatches)
        {
            if (baseValorantMatches == null || baseValorantMatches.Count == 0)
            {
                Logger.LogWarning($"{nameof(SendScheduledMessage)}: Match list is null or empty, stopping send.");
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

                SetUpPlayerField(embed, match.MatchStats, match.Matches, match.UserInfo);
            }

            SetUpMatchInfo(embed, setupMatchStats, setupMatches);
            long? matchEndUnix = setupMatches.Game_Start is long gameStart ? gameStart + setupMatches.Game_Length : null;
            return (userUpdated, embed, setupMatches.Match_Id, matchEndUnix);
        }

        /// <summary>
        /// Sends one recap embed for a match to a channel. Handles one or many tracked users: each user gets a player field.
        /// Thumbnail is the agent for a single user and the map for several.
        /// </summary>
        private async Task SendMatchRecap(List<BaseValorantMatch> baseValorantMatches, ulong channelId)
        {
            (string userUpdated, EmbedBuilder embed, string matchId, long? matchEndUnix)? built = BuildMatchRecapEmbed(baseValorantMatches);
            if (built == null)
            {
                return;
            }

            await _notifier.SendEmbedAsync(channelId, built.Value.userUpdated, built.Value.embed);
            if (built.Value.matchEndUnix is long matchEndUnix)
            {
                double delaySeconds = (_timeProvider.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(matchEndUnix)).TotalSeconds;
                _recapDelay.Record(Math.Max(0, delaySeconds));
            }

            bool isSingleUser = baseValorantMatches.Count == 1;
            Logger.LogInformation(isSingleUser
                ? $"{nameof(SendScheduledMessage)}: Successfully sending user data for {baseValorantMatches[0].UserInfo.Val_username}#{baseValorantMatches[0].UserInfo.Val_tagname}"
                : $"{nameof(SendScheduledMessage)}: Successfully sending users data for match id {built.Value.matchId}");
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
        public async Task<bool> UpdateCurrentTierAllUsers(IReadOnlyCollection<BaseValorantMatch> matches)
        {
            if (matches == null || matches.Count == 0)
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
                    if (_outboxEnabled)
                    {
                        string nowIso = OutboxExtension.FormatUtc(NowUtc);
                        string payloadJson = OutboxEmbedPayload.FromEmbedBuilder(userUpdated, embed).ToJson();
                        List<Outbox> rankRows = channelIds.Select(channelId => new Outbox(
                            kind: Outbox.KindRankChange,
                            target_channel_id: channelId,
                            payload_json: payloadJson,
                            dedupe_key: $"rank_change:{match.Matches.Match_Id}:{match.UserInfo.Val_puuid}:{channelId}",
                            status: Outbox.StatusPending,
                            attempts: 0,
                            next_attempt_at: nowIso,
                            last_error: null,
                            created_at: nowIso,
                            sent_at: null)).ToList();
                        if (rankRows.Count > 0)
                        {
                            OutboxExtension.InsertRows(rankRows);
                        }
                    }
                    else
                    {
                        foreach (ulong channelId in channelIds)
                        {
                            await _notifier.SendEmbedAsync(channelId, userUpdated, embed);
                        }
                    }
                }
            }

            return true;
        }

        #endregion Check users

        #region Daily Check

        private async Task DailyLoopAsync(TimeSpan initialDelay, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(initialDelay, cancellationToken);
                using PeriodicTimer timer = new(TimeSpan.FromDays(1));
                do
                {
                    await SendDailyCheckTimer();
                }
                while (await timer.WaitForNextTickAsync(cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutting down.
            }
        }

        /// <summary>
        /// Daily timer function.
        /// </summary>
        private async Task SendDailyCheckTimer()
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
            await SendDueReports(episodeActInfos);
            await UpdateDiscordBotConfig();
            // With the outbox on this means "queued"; delivery shows in the outbox gauges.
            Interlocked.Exchange(ref _dailyLastSuccessUnix, _timeProvider.GetUtcNow().ToUnixTimeSeconds());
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
                Logger.LogWarning("Daily report job: the outbox is disabled, so the bot's own timer posts the report. Nothing to do.");
                return 0;
            }

            // The window ends at today's 11:00 UTC: an earlier run would queue a partial report under today's dedupe key.
            if (NowUtc.Hour < 11)
            {
                Logger.LogWarning($"Daily report job: refusing to run before 11:00 UTC (now {NowUtc:HH:mm}).");
                return 0;
            }

            await SendDueReports(EpisodeActExtension.GetEpisodeActInfosForEndDate(NowUtc));
            Logger.LogInformation($"Daily report job: {_reportRowsQueued} row(s) queued, {_reportRowsDuplicate} already queued, {_reportChannelFailures} channel(s) failed.");
            // A retry is safe, the dedupe keys skip what already went in.
            return _reportChannelFailures == 0 ? 0 : 1;
        }

        private int _reportRowsQueued;
        private int _reportRowsDuplicate;
        private int _reportChannelFailures;

        private async Task SendDailyReport()
        {
            DateTime nowUTC = NowUtc;
            DateTime endDateUTC = new(nowUTC.Year, nowUTC.Month, nowUTC.Day, 11, 0, 0, DateTimeKind.Utc);
            DateTime startDateUTC = endDateUTC.AddDays(-1).AddSeconds(1);

            Logger.LogInformation($"Starting {nameof(SendDailyReport)}: {startDateUTC} - {endDateUTC} UTC");

            Dictionary<string, (int, EmbedFieldBuilder)> embedFieldBuildersPuuid = SetupReport(startDateUTC, endDateUTC);

            await SendReport("Daily Report Summary", "Let's see who played today..", embedFieldBuildersPuuid, $"{endDateUTC:yyyy-MM-dd}:daily");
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
        private async Task SendReport(string title, string description, Dictionary<string, (int, EmbedFieldBuilder)> embedFieldBuildersPuuid, string reportKey)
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

                    List<EmbedBuilder> pages = BuildReportPages(title, description, fieldByChannels);
                    if (_outboxEnabled)
                    {
                        EnqueueReportPages(pages, channelId, reportKey);
                        continue;
                    }

                    foreach (EmbedBuilder page in pages)
                    {
                        await _notifier.SendEmbedAsync(channelId, null, page);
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
        private void EnqueueReportPages(List<EmbedBuilder> pages, ulong channelId, string reportKey)
        {
            string nowIso = OutboxExtension.FormatUtc(NowUtc);
            int inserted = OutboxExtension.InsertRows(pages.Select((page, i) => new Outbox(
                kind: Outbox.KindDailyReport,
                target_channel_id: channelId,
                payload_json: OutboxEmbedPayload.FromEmbedBuilder(null, page).ToJson(),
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

        /// <summary>
        /// For the /healthz probe (#257). Unhealthy once no poll tick has finished within <paramref name="limit"/> (default 15 minutes,
        /// longer than the 10-minute watchdog so the watchdog acts first; this is the backstop if it dies). Healthy before Start.
        /// </summary>
        public bool IsPollHealthy(TimeSpan? limit = null)
        {
            long last = Interlocked.Read(ref _lastTickFinished);
            return last == 0 || Stopwatch.GetElapsedTime(last) < (limit ?? HealthStallLimit);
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

        /// <summary>Runs one outbox dispatch pass on demand. Used by tests.</summary>
        internal Task<int> RunOutboxDispatchAsync(CancellationToken cancellationToken = default) => _outboxDispatcher.DispatchDueAsync(cancellationToken);

        private async Task OutboxLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                using PeriodicTimer timer = new(DefaultOutboxPollInterval);
                while (await timer.WaitForNextTickAsync(cancellationToken))
                {
                    await SendOutboxTimer(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutting down.
            }
        }

        private async Task SendOutboxTimer(CancellationToken cancellationToken)
        {
            try
            {
                await _outboxDispatcher.DispatchDueAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Error: {nameof(SendOutboxTimer)} - {ex.Message}");
            }
        }

        /// <summary>
        /// Graceful shutdown: cancels the HenrikDev calls and waits for running work, so stored matches still get their recap.
        /// Gives up after <paramref name="timeout"/>.
        /// </summary>
        public async Task StopAsync(TimeSpan timeout)
        {
            Task[] loops;
            lock (SendMessageTimerLock)
            {
                loops = new[] { ScheduledMessageTimer, DailyCheckTimer, OutboxDispatcherTimer }.OfType<Task>().ToArray();
            }

            // The watchdog must not exit the process during the wait below.
            _watchdogStop.Set();
            await _stopping.CancelAsync();
            try
            {
                await Task.WhenAll(loops).WaitAsync(timeout);
                Logger.LogInformation("Shutdown: all running work finished.");
            }
            catch (TimeoutException)
            {
                Logger.LogWarning($"Shutdown: work was still running after {timeout.TotalSeconds:0}s, exiting anyway.");
            }
        }

        /// <summary>
        /// Stops the loops without waiting for them (production shuts down through <see cref="StopAsync"/>).
        /// <see cref="Start"/> does nothing afterwards.
        /// </summary>
        public void Dispose()
        {
            _stopping.Cancel();
            lock (SendMessageTimerLock)
            {
                _disposed = true;
                _watchdogStop.Set();
                Meter.Dispose();
                ScheduledMessageTimer = DailyCheckTimer = OutboxDispatcherTimer = null;
            }

            GC.SuppressFinalize(this);
        }

        #endregion Timer Utils

        #endregion
    }
}
