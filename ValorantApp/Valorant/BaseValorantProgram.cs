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
        private readonly IHenrikApi _henrikApi;
        private readonly IDiscordNotifier _notifier;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<BaseValorantProgram> Logger;
        private readonly bool _outboxEnabled;
        private readonly OutboxDispatcher _outboxDispatcher;
        private readonly RrUpdates _rrUpdates;
        private readonly PollLoop _pollLoop;
        private readonly RecapEmbeds _recapEmbeds;

        /// <summary>Current UTC time from the injected clock (the system clock in production).</summary>
        internal DateTime NowUtc => _timeProvider.GetUtcNow().UtcDateTime;
        private DateTime? _silentBefore;
        // Dev-only command adds one ID per manual run; the set is cleared on restart.
        private readonly ConcurrentDictionary<string, byte> _devRecapMatches = new();

        internal void AllowDevMatchRecap(string matchId) => _devRecapMatches.TryAdd(matchId, 0);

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
            _henrikApi = henrikApi;
            _notifier = notifier;
            _timeProvider = timeProvider ?? TimeProvider.System;
            Logger = logger;
            _recapEmbeds = new RecapEmbeds(logger);
            _outboxEnabled = outboxEnabled;
            _tickDuration = Meter.CreateHistogram<double>("poll.tick.duration", "s");
            _recapDelay = Meter.CreateHistogram<double>("match.recap.delay", "s");
            _matchesFound = Meter.CreateCounter<long>("matches.found");
            _pollFailures = Meter.CreateCounter<long>("poll.player.failures");
            _sendFailures = Meter.CreateCounter<long>("discord.send.failures");
            _outboxSends = Meter.CreateCounter<long>("outbox.sends");
            _rrUpdates = new RrUpdates(_notifier, Logger, _timeProvider, () => _users, SendOrEnqueueRankChangeAsync);
            _outboxDispatcher = new OutboxDispatcher(_notifier, Logger, _timeProvider, _outboxSends, recapDelayHistogram: _recapDelay, rrUpdateHandler: _rrUpdates.ProcessRrUpdateAsync);

            _pollLoop = new PollLoop(Logger, SendScheduledMessage);

            // Read on the scrape thread, so it keeps rising while the poller is hung.
            Meter.CreateObservableGauge("poll.seconds.since.last.tick", () => _pollLoop.SecondsSinceLastTick());
            Meter.CreateObservableGauge("players.tracked", () => _users.Count);
            // Read from the database so it survives restarts and picks up the CronJob process (#319).
            try
            {
                DailyReportStatusExtension.SeedLastSuccess(_timeProvider.GetUtcNow().ToUnixTimeSeconds());
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Could not seed daily_report_status on startup.");
            }
            Meter.CreateObservableGauge("daily.report.last.success.timestamp", () =>
            {
                try
                {
                    long? v = DailyReportStatusExtension.GetLastSuccess();
                    _dailyLastSuccessReadFailed = false;
                    return v.HasValue ? new[] { new Measurement<long>(v.Value) } : Array.Empty<Measurement<long>>();
                }
                catch (Exception ex)
                {
                    if (!_dailyLastSuccessReadFailed)
                    {
                        _dailyLastSuccessReadFailed = true;
                        Logger.LogWarning(ex, "Could not read daily_report_status.");
                    }
                    return Array.Empty<Measurement<long>>();
                }
            });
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
            _dailyReports = new DailyReports(_notifier, Logger, _timeProvider, _outboxEnabled, _sendFailures, () => _users, () => _usersLoaded, GetGapUsers, UpdateDiscordBotConfig);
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

                _dailyReports.CatchUpDue = true;
                _pollLoop.SetInterval(pollInterval);
                CancellationToken stopping = _stopping.Token;
                DateTime now = NowUtc;
                DateTime nextDaily = now + TimerUtils.TimeSpanUntilUTC(11, 0, 0, now);
                // Task.Run: with a zero delay the first tick would otherwise run inside this lock.
                ScheduledMessageTimer = Task.Run(() => _pollLoop.PollLoopAsync(pollInitialDelay ?? PollLoop.DefaultPollInitialDelay, stopping));
                DailyCheckTimer = Task.Run(() => DailyLoopAsync(nextDaily, stopping));
                if (_outboxEnabled)
                {
                    OutboxDispatcherTimer = Task.Run(() => OutboxLoopAsync(stopping));
                }

                _pollLoop.StartWatchdog(stallLimit, onStall);
            }
        }

        #region Globals

        private volatile ConcurrentDictionary<string, BaseValorantUser> _users = new();
        private readonly object _reloadLock = new();

        private const int UsersPerTick = 15;

        internal Action<IEnumerable<string>, DateTime, DateTime> PersistPollCursor = ValorantUsersExtension.UpdatePollCursor;

        private readonly SemaphoreSlim _tickGuard = new(1, 1);
        internal TimeSpan TickDeadline { get => _pollLoop.TickDeadline; set => _pollLoop.TickDeadline = value; }

        /// <summary>Time one rr_update attempt may spend on MMR calls, for all its players together. Settable for tests.</summary>
        internal TimeSpan RrUpdateMmrBudget { get => _rrUpdates.RrUpdateMmrBudget; set => _rrUpdates.RrUpdateMmrBudget = value; }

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

        private long _lastMatchFoundUnix;
        private bool _dailyLastSuccessReadFailed;
        private bool _usersLoaded;
        private readonly DailyReports _dailyReports;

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
            if (_users.TryGetValue(puuid, out BaseValorantUser? valorantUser))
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
            return _users.ContainsKey(puuid);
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

        public Task ReloadFromDB()
        {
            ReloadUsers();
            return Task.CompletedTask;
        }

        private void ReloadUsers()
        {
            lock (_reloadLock)
            {
                try
                {
                    ValorantUsersExtension.ExpireDue(NowUtc);
                    List<ValorantUsers> allValorantUsers = ValorantUsersExtension.GetAllRows();
                    ConcurrentDictionary<string, BaseValorantUser> next = new();
                    foreach (ValorantUsers user in allValorantUsers.Where(user => user.Expires_at == null || user.Is_active))
                    {
                        next.TryAdd(user.Val_puuid, new BaseValorantUser(user, _henrikApi, Logger));
                    }
                    _users = next;
                    _usersLoaded = true;
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, ex.Message);
                }
            }
        }

        #endregion

        #region Check matches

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
                _outboxSends.Add(0, new KeyValuePair<string, object?>("outcome", "skipped"));
            }

            _touchExternalCounters?.Invoke();
        }

        private async Task SendScheduledMessage(CancellationToken cancellationToken)
        {
            if (!await _tickGuard.WaitAsync(0))
            {
                Logger.LogWarning("Poll tick skipped: previous tick is still running.");
                return;
            }

            try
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
            finally
            {
                _tickGuard.Release();
            }
        }

        private async Task SendNewMatches(CancellationToken cancellationToken)
        {
            if (_users.Values.Any(user => user.UserInfo.Expires_at <= NowUtc))
                ReloadUsers();

            List<ValorantUsers> gaps = GetGapUsers();
            if (gaps.Count > 0)
            {
                _dailyReports.CatchUpDue = true;
                try { await BackfillAsync(gaps.Take(UsersPerTick), cancellationToken); }
                finally { _silentBefore = NowUtc; }
                return;
            }
            if (_dailyReports.CatchUpDue && _outboxEnabled && _usersLoaded)
            {
                try { await _dailyReports.CatchUpReportsAsync(cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { Logger.LogWarning("Report catch-up failed ({ErrorType}).", ex.GetType().Name); }
            }

            // The token stops here: these matches must still be stored and posted. With the outbox off they are already stored.
            ConcurrentDictionary<string, BaseValorantMatch> usersMatchStats = await UpdateMatchQueueUsers(cancellationToken);

            if (usersMatchStats.IsEmpty)
            {
                return;
            }

            // Oldest first, so recaps post in order and the newest match sets the final tier.
            List<BaseValorantMatch> found = usersMatchStats.Values.OrderBy(x => x.Matches.Game_Start).ToList();
            HashSet<(string Player, string Match)> foundPairs = found
                .Select(m => (m.UserInfo.Val_puuid, m.Matches.Match_Id)).ToHashSet();
            HashSet<(string Player, string Match)> late = found
                .Where(m => ModesExtension.ModeFromString(m.Matches.Mode.Safe()) == Modes.Competitive
                    && m.Matches.Game_Start is long start
                    && MatchStatsExtension.GetNewerCompMatchIds(m.UserInfo.Val_puuid, start)
                        .Any(id => !foundPairs.Contains((m.UserInfo.Val_puuid, id))))
                .Select(m => (m.UserInfo.Val_puuid, m.Matches.Match_Id)).ToHashSet();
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

            HashSet<string> unsaved = [];
            HashSet<string> silent = [];
            foreach (string matchid in matchIds)
            {
                List<BaseValorantMatch> sortedByMatch = usersMatchStats.Values.Where(x => x.Matches.Match_Id == matchid).ToList();

                if (!_devRecapMatches.ContainsKey(matchid) && _silentBefore is DateTime cutoff && sortedByMatch[0].Matches.Game_Start is long start
                    && start + sortedByMatch[0].Matches.Game_Length <= new DateTimeOffset(cutoff).ToUnixTimeSeconds())
                {
                    silent.Add(matchid);
                    if (_outboxEnabled)
                    {
                        try { OutboxExtension.InsertRecaps([], null, sortedByMatch[0].Matches, sortedByMatch.Select(m => m.MatchStats).ToList()); }
                        catch (Exception ex)
                        {
                            Logger.LogWarning("Silent match storage failed ({ErrorType}).", ex.GetType().Name);
                            unsaved.Add(matchid);
                            _tickMatches--;
                            _tickFailed += sortedByMatch.Count;
                        }
                    }
                    continue;
                }

                HashSet<ulong> channelsToSend = [];
                if (ModesExtension.ModeFromString(sortedByMatch[0].Matches.Mode.Safe()) != Modes.TeamDeathmatch)
                {
                    sortedByMatch.ForEach(x => channelsToSend.UnionWith(GetValorantUser(x.UserInfo.Val_puuid)?.ChannelIds ?? new HashSet<ulong>()));
                }

                Dictionary<string, int> streaks = [];
                foreach (BaseValorantMatch playerMatch in sortedByMatch)
                {
                    try { streaks[playerMatch.UserInfo.Val_puuid] = MatchStatsExtension.GetCompetitiveStreak(playerMatch.MatchStats, playerMatch.Matches); }
                    catch (Exception ex) { Logger.LogWarning("Streak lookup failed ({ErrorType}).", ex.GetType().Name); }
                }

                List<Outbox> recapRows = [];
                List<RrUpdateRecapTarget> recapTargets = [];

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
                        if (!_outboxEnabled)
                        {
                            await SendMatchRecap(sortedByMatchAndChannel, channelId, streaks);
                        }
                        else if (BuildMatchRecapOutboxRow(sortedByMatchAndChannel, channelId, streaks) is Outbox recapRow)
                        {
                            recapRows.Add(recapRow);
                            recapTargets.Add(new RrUpdateRecapTarget
                            {
                                DedupeKey = recapRow.Dedupe_key,
                                Players = sortedByMatchAndChannel.Select(m => m.UserInfo.Val_puuid).ToList(),
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        _sendFailures.Add(1, new KeyValuePair<string, object?>("kind", "recap"));
                        // One failing channel must not drop the other recaps or the tier update. The match is still stored, without this recap, so it is not retried (#193).
                        Logger.LogError(ex, $"{nameof(SendMatchRecap)}: Failed to send recap for match id {matchid} to channel {channelId} (Discord code {(ex as Discord.Net.HttpException)?.DiscordCode}). {ex.Message}");
                    }
                }

                if (_outboxEnabled && !QueueRecaps(matchid, sortedByMatch, recapRows, recapTargets, late))
                {
                    unsaved.Add(matchid);
                    _tickMatches--;
                    _tickFailed += sortedByMatch.Count;
                }
            }

            // No rank notice or new tier for a match that was not stored: it is processed again on a later tick.
            found.RemoveAll(m => unsaved.Contains(m.Matches.Match_Id) || silent.Contains(m.Matches.Match_Id) || late.Contains((m.UserInfo.Val_puuid, m.Matches.Match_Id)));
            await UpdateCurrentTierAllUsers(found);

            return;
        }

        private List<ValorantUsers> GetGapUsers() => ValorantUsersExtension.GetAllRows()
            .Where(u => u.Is_active && u.Last_polled_at.HasValue && u.Last_polled_at.Value < NowUtc.AddMinutes(-15))
            .OrderBy(u => u.Last_polled_at).ToList();

        private static bool EndedBeforeActivation(MatchJson match, ValorantUsers user)
        {
            var metadata = match.Metadata;
            return user.Active_since.HasValue && metadata != null && metadata.Game_Start > 0
                && DateTimeOffset.FromUnixTimeSeconds((long)metadata.Game_Start + metadata.Game_Length).UtcDateTime <= user.Active_since.Value;
        }

        private async Task BackfillAsync(IEnumerable<ValorantUsers> users, CancellationToken cancellationToken)
        {
            if (!_usersLoaded) return;
            using CancellationTokenSource deadline = _pollLoop.CreateDeadline(cancellationToken);
            foreach (ValorantUsers user in users)
            {
                bool advance = true;
                bool reached = false;
                try
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (GetValorantUser(user.Val_puuid) == null) continue;
                    var result = await _henrikApi.Match(user.Val_affinity, user.Val_puuid, Modes.Unknown, Maps.Unknown, 10, deadline.Token);
                    reached = true;
                    if (result.Status != HenrikStatus.Ok) Logger.LogWarning("Backfill match request returned {Status}.", result.Status);
                    var missing = (result.Data ?? []).Where(m => m.Metadata?.MatchId != null
                        && !EndedBeforeActivation(m, user)
                        && !MatchStatsExtension.MatchIdExistsForUser(m.Metadata.MatchId, user.Val_puuid)).ToList();
                    List<MmrHistoryJson> history = [];
                    if (missing.Any(m => ModesExtension.ModeFromString(m.Metadata?.Mode ?? "") == Modes.Competitive))
                    {
                        try
                        {
                            var mmr = await _henrikApi.MmrHistory(user.Val_affinity, user.Val_puuid, deadline.Token);
                            if (mmr.Status != HenrikStatus.Ok) Logger.LogWarning("Backfill MMR request returned {Status}.", mmr.Status);
                            history = mmr.Data ?? [];
                        }
                        catch (Exception ex) when (!deadline.IsCancellationRequested)
                        {
                            Logger.LogWarning("Backfill MMR unavailable ({ErrorType}); RR remains unknown.", ex.GetType().Name);
                        }
                    }
                    foreach (MatchJson match in missing)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        try
                        {
                            MatchStats? stats = MatchStatsExtension.CreateFromJson(match, history.FirstOrDefault(m => m.Match_id == match.Metadata?.MatchId), user.Val_puuid);
                            Matches? row = MatchesExtension.CreateFromJson(match);
                            if (stats != null && row != null) OutboxExtension.InsertRecaps([], null, row, [stats]);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { Logger.LogWarning("Backfill match failed ({ErrorType}).", ex.GetType().Name); }
                    }
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    advance = false;
                    cancellationToken.ThrowIfCancellationRequested();
                    return;
                }
                catch (HttpRequestException ex) when (!reached && (ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError))
                {
                    advance = false;
                    Logger.LogWarning("Backfill deferred: HenrikDev could not be reached.");
                    return;
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("Backfill failed ({ErrorType}).", ex.GetType().Name);
                }
                finally
                {
                    if (advance && !deadline.IsCancellationRequested)
                    {
                        DateTime now = NowUtc;
                        int cycles = Math.Max(1, (int)Math.Ceiling(ValorantUsersExtension.GetActiveUserCount() / (double)UsersPerTick));
                        PersistPollCursor([user.Val_puuid], now, now + TimeSpan.FromTicks(PollLoop.DefaultPollInterval.Ticks * cycles));
                    }
                    _pollLoop.RecordProgress();
                }
            }
        }

        /// <summary>
        /// Polls the next batch and returns its new matches, also when cancelled part way.
        /// With the outbox off they are already stored; with it on, the caller stores them together with their queue rows.
        /// </summary>
        public async Task<ConcurrentDictionary<string, BaseValorantMatch>> UpdateMatchQueueUsers(CancellationToken cancellationToken = default)
        {
            ConcurrentDictionary<string, BaseValorantMatch> userMatchStats = new();
            if (_users.IsEmpty)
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
            using CancellationTokenSource tickCts = _pollLoop.CreateDeadline(cancellationToken);
            CancellationToken tickToken = tickCts.Token;

            int currentIndex = 0;
            try
            {
                Dictionary<string, Task<HenrikResult<MatchJson>>> matchTasks = await GetQueueUsersMatchStats(queueUsers, tickToken);
                // TODO: this will skip a users match if they have multiple entries
                // an example of multiple entries - restarts app, 3 games have passed with different users.

                for (; currentIndex < queueUsers.Count; currentIndex++)
                {
                    BaseValorantUser? user = GetValorantUser(queueUsers[currentIndex]);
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
                        var matchResult = await matchTasks[user.Puuid];
                        MatchJson? match = matchResult.Data;

                        if (match == null
                            || match.Metadata?.MatchId == null)
                        {
                            if (matchResult.Status == HenrikStatus.Ok && match == null)
                            {
                                Logger.LogDebug($"No matches returned. PUUID: {user.Puuid}");
                            }
                            else
                            {
                                Logger.LogWarning($"MatchJson is null or incorrect. PUUID: {user.Puuid}, status: {matchResult.Status}");
                            }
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

                        var newlyProcessed = await ProcessPolledMatch(match, userMatchStats, tickToken);
                        foreach (BaseValorantUser player in newlyProcessed)
                        {
                            try
                            {
                                var history = await player.GetLatestMatchMMR(tickToken);
                                string? historyId = history?.Match_id;
                                if (string.IsNullOrEmpty(historyId)
                                    || history!.Date_raw < new DateTimeOffset(NowUtc.AddDays(-3)).ToUnixTimeSeconds()
                                    || MatchStatsExtension.MatchIdExistsForUser(historyId, player.Puuid)
                                    || userMatchStats.ContainsKey($"{player.Puuid}:{historyId}"))
                                {
                                    continue;
                                }

                                var result = await player.GetLastCompetitiveMatch(tickToken);
                                MatchJson? recovered = result.Data;
                                if (recovered?.Metadata?.MatchId != historyId
                                    || ModesExtension.ModeFromString(recovered.Metadata.Mode ?? "") != Modes.Competitive)
                                {
                                    Logger.LogWarning("Competitive recovery did not return the match from MMR history.");
                                    continue;
                                }

                                await ProcessPolledMatch(recovered, userMatchStats, tickToken, player.Puuid, history);
                            }
                            catch (Exception ex) when (!tickToken.IsCancellationRequested)
                            {
                                Logger.LogWarning($"Competitive match recovery failed ({ex.GetType().Name}).");
                            }
                        }

                        tickToken.ThrowIfCancellationRequested();
                    }
                    catch (Exception ex) when (!tickToken.IsCancellationRequested)
                    {
                        if (ex is HttpRequestException or TaskCanceledException or TimeoutException)
                        {
                            Logger.ApiError($"Error updating user: {ex}");
                            Logger.LogError($"API request failed when updating user ({ex.GetType().Name}). See the API log (apilogs.txt) for details.");
                        }
                        else
                        {
                            Logger.LogError(ex, $"Error: {ex.Message} - when updating user {user.UserInfo.Val_username}");
                        }
                        _tickFailed++;
                    }
                }
            }
            catch (OperationCanceledException) when (tickToken.IsCancellationRequested)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    int unfinished = queueUsers.Count - currentIndex;
                    _tickFailed += unfinished;
                    Logger.LogError($"Poll tick exceeded {TickDeadline.TotalSeconds:0.#}s deadline: {unfinished} of {queueUsers.Count} players were not finished.");
                }
                // Matches stored so far are still returned, so their recaps go out.
            }
            catch (Exception e)
            {
                bool network = e is HttpRequestException or TaskCanceledException or TimeoutException;
                if (network)
                {
                    Logger.ApiError($"Error in {nameof(UpdateMatchQueueUsers)}: {e}");
                    Logger.LogError($"API request failed in {nameof(UpdateMatchQueueUsers)} ({e.GetType().Name}). See the API log (apilogs.txt) for details.");
                }
                else
                {
                    Logger.LogError(e, $"Error: {e.Message} - in {nameof(UpdateMatchQueueUsers)}");
                }
                _tickFailed = _tickPolled;
            }
            finally
            {
                try
                {
                    // Shutdown keeps the batch in place; a deadline rotates unfinished players first and puts the hanging player last so it cannot starve others.
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        DateTime now = NowUtc;
                        int activeUsers = ValorantUsersExtension.GetActiveUserCount();
                        int cycles = Math.Max(1, (int)Math.Ceiling(activeUsers / (double)UsersPerTick));
                        DateTime nextPollAt = now + TimeSpan.FromTicks(PollLoop.DefaultPollInterval.Ticks * cycles);
                        IEnumerable<string> order = tickToken.IsCancellationRequested
                            ? queueUsers.Skip(currentIndex + 1).Concat(queueUsers.Take(currentIndex + 1))
                            : queueUsers;
                        PersistPollCursor(order, now, nextPollAt);
                    }
                }
                catch (Exception ex)
                {
                    // Matches found so far must still be stored and posted even if cursor persistence fails.
                    Logger.LogError(ex, $"Error: {ex.Message} - updating poll cursor in {nameof(UpdateMatchQueueUsers)}");
                }
            }

            return userMatchStats;
        }

        private async Task<List<BaseValorantUser>> ProcessPolledMatch(
            MatchJson match, ConcurrentDictionary<string, BaseValorantMatch> userMatchStats,
            CancellationToken tickToken, string? historyPuuid = null, MmrHistoryJson? knownHistory = null)
        {
            List<BaseValorantUser> newlyProcessed = new();
            bool isComp = ModesExtension.ModeFromString(match.Metadata?.Mode ?? "") == Modes.Competitive;
            foreach (BaseValorantUser userInMatch in CheckValorantUsersInMatch(match, null))
            {
                if (EndedBeforeActivation(match, userInMatch.UserInfo)
                    || MatchStatsExtension.MatchIdExistsForUser(match.Metadata.MatchId, userInMatch.UserInfo.Val_puuid)
                    || (_outboxEnabled && userMatchStats.ContainsKey($"{userInMatch.UserInfo.Val_puuid}:{match.Metadata.MatchId}")))
                {
                    continue;
                }

                MmrHistoryJson? mmrHistory = null;
                if (isComp)
                {
                    if (userInMatch.Puuid == historyPuuid)
                    {
                        mmrHistory = knownHistory;
                    }
                    else if (_outboxEnabled)
                    {
                        if (!tickToken.IsCancellationRequested)
                        {
                            try
                            {
                                mmrHistory = await userInMatch.GetMatchMMR(match.Metadata.MatchId, tickToken);
                            }
                            catch (Exception ex)
                            {
                                Logger.LogWarning($"MMR history unavailable for match {match.Metadata.MatchId}; saving as pending ({ex.GetType().Name}).");
                            }
                        }
                    }
                    else
                    {
                        mmrHistory = await userInMatch.GetMatchMMR(match.Metadata.MatchId, tickToken);
                    }
                }

                if (CheckMatch(match, mmrHistory, userInMatch.UserInfo.Val_puuid, userMatchStats, out string errorMessage))
                {
                    Logger.LogInformation($"Match stats updated for {userInMatch.UserInfo.Val_username}#{userInMatch.UserInfo.Val_tagname}. Match ID: {match.Metadata.MatchId}, Match Date: {match.Metadata.Game_Start_Patched.Safe()}");
                    if (!isComp) newlyProcessed.Add(userInMatch);
                }
                else
                {
                    Logger.LogWarning($"Match stats did not update for {userInMatch.UserInfo.Val_username}#{userInMatch.UserInfo.Val_tagname}.\n{errorMessage}");
                }
            }
            tickToken.ThrowIfCancellationRequested();
            return newlyProcessed;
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
            if (!_outboxEnabled
                && isComp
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
                if (!_outboxEnabled)
                {
                    MatchesExtension.InsertRow(matches);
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

            // Per player and match: one tick can find two new matches for a player (#287).
            userMatchStats.TryAdd($"{puuid}:{matches.Match_Id}", new BaseValorantMatch(matchStats, matches, valorantUser.UserInfo, Logger));
            if (!_outboxEnabled)
            {
                MatchStatsExtension.InsertRow(matchStats);
            }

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

            ConcurrentDictionary<string, BaseValorantUser> users = _users;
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
                    || !users.TryGetValue(matchPlayer.Puuid, out BaseValorantUser? valorantUser)
                    )
                {
                    continue;
                }

                usersInMatch.Add(valorantUser);
            }

            return usersInMatch;
        }

        private async Task<Dictionary<string, Task<HenrikResult<MatchJson>>>> GetQueueUsersMatchStats(IEnumerable<string> users, CancellationToken cancellationToken)
        {
            Dictionary<string, Task<HenrikResult<MatchJson>>> matchTasks = new();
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
        private async Task<HenrikResult<MatchJson>> GetLastMatchOrNull(BaseValorantUser user, CancellationToken cancellationToken)
        {
            try
            {
                HenrikResult<MatchJson> result = await user.GetLastMatch(cancellationToken);
                if (result.Status == HenrikStatus.Timeout)
                {
                    Logger.LogError($"Failed to get the last match for PUUID: {user.Puuid}. The request timed out.");
                }
                return result;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // No stack trace for network errors (as in the caller's catch): up to 15 per tick would flood the log during an outage.
                bool network = ex is HttpRequestException or TaskCanceledException;
                if (network)
                {
                    Logger.ApiOnlyWarning($"Failed to get the last match: {ex}");
                    Logger.LogError($"Failed to get the last match ({ex.GetType().Name}). See the API log (apilogs.txt) for details.");
                }
                else
                {
                    Logger.LogError(ex, $"Failed to get the last match for PUUID: {user.Puuid}. {ex.Message}");
                }
                return new HenrikResult<MatchJson>(HenrikStatus.ServerError, null);
            }
        }

        #region Check Matches - Helpers Discord Message

        private static string ComputePlayersHash(IEnumerable<string> puuids)
        {
            string joined = string.Join(",", puuids.OrderBy(p => p, StringComparer.Ordinal));
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }

        /// <summary>
        /// Stores a match and queues its recaps in one transaction, with an rr_update row when a player's RR is still missing.
        /// Returns false when nothing was stored.
        /// </summary>
        private bool QueueRecaps(string matchid, List<BaseValorantMatch> sortedByMatch, List<Outbox> recapRows, List<RrUpdateRecapTarget> recapTargets, HashSet<(string Player, string Match)> late)
        {
            DateTime now = NowUtc;
            List<string> pendingPlayers = sortedByMatch
                .Where(m => RecapEmbeds.IsRrPending(m.MatchStats, m.Matches.Mode))
                .Select(m => m.UserInfo.Val_puuid)
                .Distinct()
                .ToList();

            Outbox? rrUpdateRow = null;
            if (pendingPlayers.Count > 0)
            {
                string allPlayersHash = ComputePlayersHash(sortedByMatch.Select(m => m.UserInfo.Val_puuid));
                string nextAttemptIso = OutboxExtension.FormatUtc(now.Add(OutboxDispatcher.RrUpdateFirstDelay));
                RrUpdatePayload rrPayload = new()
                {
                    MatchId = matchid,
                    PendingPlayers = pendingPlayers,
                    SuppressRankNoticePlayers = pendingPlayers.Where(p => late.Contains((p, matchid))).ToList(),
                    Recaps = recapTargets,
                };
                rrUpdateRow = new Outbox(
                    kind: Outbox.KindRrUpdate,
                    target_channel_id: 0,
                    payload_json: rrPayload.ToJson(),
                    dedupe_key: $"{Outbox.KindRrUpdate}:{matchid}:{allPlayersHash}",
                    status: Outbox.StatusPending,
                    attempts: 0,
                    next_attempt_at: nextAttemptIso,
                    last_error: null,
                    created_at: OutboxExtension.FormatUtc(now),
                    sent_at: null);
            }

            List<(Outbox Row, Exception Error)> failures;
            try
            {
                failures = OutboxExtension.InsertRecaps(recapRows, rrUpdateRow, sortedByMatch[0].Matches, sortedByMatch.Select(m => m.MatchStats).ToList());
            }
            catch (Exception ex)
            {
                // The other matches and the rank notices must still go out.
                Logger.LogError(ex, $"Failed to save match id {matchid}; nothing was stored, so it is tried again on a later tick. {ex.Message}");
                return false;
            }

            foreach ((Outbox failedRow, Exception ex) in failures)
            {
                _sendFailures.Add(1, new KeyValuePair<string, object?>("kind", "recap"));
                Logger.LogError(ex, $"{nameof(SendMatchRecap)}: Failed to send recap for match id {matchid} to channel {failedRow.Target_channel_id} (Discord code {(ex as Discord.Net.HttpException)?.DiscordCode}). {ex.Message}");
            }

            return true;
        }

        private Outbox? BuildMatchRecapOutboxRow(List<BaseValorantMatch> baseValorantMatches, ulong channelId, IReadOnlyDictionary<string, int> streaks)
        {
            (string userUpdated, EmbedBuilder embed, string matchId, long? matchEndUnix)? built = _recapEmbeds.BuildMatchRecapEmbed(baseValorantMatches, streaks);
            if (built == null)
            {
                return null;
            }

            string playersHash = ComputePlayersHash(baseValorantMatches.Select(m => m.UserInfo.Val_puuid));
            string nowIso = OutboxExtension.FormatUtc(NowUtc);
            OutboxEmbedPayload payload = OutboxEmbedPayload.FromEmbedBuilder(built.Value.userUpdated, built.Value.embed);
            for (int i = 0; i < baseValorantMatches.Count; i++)
                payload.Fields[i].DiscordUserId = baseValorantMatches[i].UserInfo.Disc_id;
            payload.MatchEndUnix = built.Value.matchEndUnix;
            return new Outbox(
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
        }

        /// <summary>
        /// Sends one recap embed for a match to a channel. Handles one or many tracked users: each user gets a player field.
        /// Thumbnail is the agent for a single user and the map for several.
        /// </summary>
        private async Task SendMatchRecap(List<BaseValorantMatch> baseValorantMatches, ulong channelId, IReadOnlyDictionary<string, int> streaks)
        {
            (string userUpdated, EmbedBuilder embed, string matchId, long? matchEndUnix)? built = _recapEmbeds.BuildMatchRecapEmbed(baseValorantMatches, streaks);
            if (built == null)
            {
                return;
            }

            OutboxEmbedPayload payload = OutboxEmbedPayload.FromEmbedBuilder(built.Value.userUpdated, built.Value.embed);
            for (int i = 0; i < baseValorantMatches.Count; i++)
                payload.Fields[i].DiscordUserId = baseValorantMatches[i].UserInfo.Disc_id;
            OutboxEmbedPayload? filtered = await payload.FilterDepartedAsync(channelId, _notifier);
            if (filtered == null) return;
            await _notifier.SendEmbedAsync(channelId, filtered.Text, filtered.ToEmbedBuilder());
            if (built.Value.matchEndUnix is long matchEndUnix)
            {
                double delaySeconds = (_timeProvider.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(matchEndUnix)).TotalSeconds;
                _recapDelay.Record(Math.Max(0, delaySeconds));
            }

            Logger.LogInformation($"{nameof(SendScheduledMessage)}: Successfully sending users data for match id {built.Value.matchId}");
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
                    await SendOrEnqueueRankChangeAsync(match.Matches, match.MatchStats, valorantUser, previousTier, valorantUser.CurrentTier ?? 0);
                }
            }

            return true;
        }

        internal static string RankChangeKey(string matchId, string puuid, ulong channelId) => $"rank_change:{matchId}:{puuid}:{channelId}";

        private async Task SendOrEnqueueRankChangeAsync(Matches match, MatchStats stats, BaseValorantUser valorantUser, int previousTier, int currentTier)
        {
            EpisodeActInfos? currentAct = EpisodeActExtension.GetEpisodeActInfosForDate(NowUtc);
            if (currentAct == null)
            {
                Logger.LogWarning($"{nameof(UpdateCurrentTierAllUsers)}: no act in the table for {NowUtc:O}; add the new year's acts to EpisodeActInfos.cs");
            }
            IEnumerable<BaseValorantMatch> seasonMatchStats = currentAct == null ? Enumerable.Empty<BaseValorantMatch>() : valorantUser.GetBaseValorantMatchBySeason(currentAct);
            (string userUpdated, EmbedBuilder embed) = _recapEmbeds.BuildRankChangeEmbed(valorantUser.UserInfo, previousTier, currentTier, seasonMatchStats);

            OutboxEmbedPayload rankPayload = OutboxEmbedPayload.FromEmbedBuilder(userUpdated, embed);
            rankPayload.Fields[0].DiscordUserId = valorantUser.UserInfo.Disc_id;
            IReadOnlySet<ulong> channelIds = valorantUser.ChannelIds;
            if (_outboxEnabled)
            {
                string nowIso = OutboxExtension.FormatUtc(NowUtc);
                string payloadJson = rankPayload.ToJson();
                List<Outbox> rankRows = channelIds.Select(channelId => new Outbox(
                    kind: Outbox.KindRankChange,
                    target_channel_id: channelId,
                    payload_json: payloadJson,
                    dedupe_key: RankChangeKey(match.Match_Id, valorantUser.UserInfo.Val_puuid, channelId),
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
                    OutboxEmbedPayload? filtered = await rankPayload.FilterDepartedAsync(channelId, _notifier);
                    if (filtered != null) await _notifier.SendEmbedAsync(channelId, filtered.Text, filtered.ToEmbedBuilder());
                }
            }
        }

        #endregion Check users

        #region Daily Check

        private async Task DailyLoopAsync(DateTime nextRunUtc, CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    // A loop, as a delay can wake slightly early. One clock read per pass: a second one could make the delay negative.
                    for (TimeSpan wait = nextRunUtc - NowUtc; wait > TimeSpan.Zero; wait = nextRunUtc - NowUtc)
                    {
                        await Task.Delay(wait, cancellationToken);
                    }

                    await RunDailyStatusTimer();
                    nextRunUtc = TimerUtils.NextDailyRunUtc(NowUtc, nextRunUtc);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutting down.
            }
        }

        /// <summary>
        /// Daily status timer function. Reports are sent only by the `daily-report` CronJob.
        /// </summary>
        private async Task RunDailyStatusTimer()
        {
            Logger.LogInformation($"Starting {nameof(RunDailyStatusTimer)}");
            try
            {
                await UpdateDiscordBotConfig();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Error: {nameof(RunDailyStatusTimer)} - {ex.Message}");
            }
        }

        /// <summary>
        /// Runs what happens at 11:00 UTC in one process: the CronJob's reports (posted directly if the outbox is off)
        /// plus the bot's status update. The bot never calls this; used by the test-mode <c>daily</c> command for replays and tests.
        /// </summary>
        internal Task RunDailyCheckAsync() => _dailyReports.RunDailyCheckAsync();

        internal Task<int> RunDailyReportJobAsync() => _dailyReports.RunDailyReportJobAsync();

        internal Task<int> SendDevReport(int days, bool actReport = false) => _dailyReports.SendDevReport(days, actReport);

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

        /// <summary>For the /healthz probe (#257). See <see cref="PollLoop.IsPollHealthy"/>.</summary>
        public bool IsPollHealthy(TimeSpan? limit = null) => _pollLoop.IsPollHealthy(limit);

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
            _pollLoop.StopWatchdog();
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
                _pollLoop.StopWatchdog();
                Meter.Dispose();
                ScheduledMessageTimer = DailyCheckTimer = OutboxDispatcherTimer = null;
            }

            GC.SuppressFinalize(this);
        }

        #endregion Timer Utils

        #endregion
    }
}
