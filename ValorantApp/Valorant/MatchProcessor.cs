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
    internal class MatchProcessor
    {
        private readonly IHenrikApi _henrikApi;
        private readonly IDiscordNotifier _notifier;
        private readonly ILogger<BaseValorantProgram> Logger;
        private readonly TimeProvider _timeProvider;
        private readonly bool _outboxEnabled;
        private readonly Counter<long> _sendFailures;
        private readonly Histogram<double> _recapDelay;
        private readonly PollLoop _pollLoop;
        private readonly RecapEmbeds _recapEmbeds;
        private readonly Func<ConcurrentDictionary<string, BaseValorantUser>> _users;
        private readonly Func<bool> _usersLoaded;
        private readonly Func<string, BaseValorantUser?> GetValorantUser;
        private readonly Action<IEnumerable<string>, DateTime, DateTime> PersistPollCursor;
        private readonly Func<IReadOnlyCollection<BaseValorantMatch>, Task<bool>> UpdateCurrentTierAllUsers;
        private readonly int UsersPerTick;
        private DateTime NowUtc => _timeProvider.GetUtcNow().UtcDateTime;
        private TimeSpan TickDeadline => _pollLoop.TickDeadline;
        private DateTime? _silentBefore;
        // Dev-only command adds one ID per manual run; the set is cleared on restart.
        private readonly ConcurrentDictionary<string, byte> _devRecapMatches = new();
        // Counts for the "Poll tick finished" line. Ticks never overlap, so plain fields are enough.
        internal int _tickPolled, _tickMatches, _tickFailed;
        private long _lastMatchFoundUnix;
        internal long LastMatchFoundUnix { get => Interlocked.Read(ref _lastMatchFoundUnix); set => Interlocked.Exchange(ref _lastMatchFoundUnix, value); }
        internal DateTime? SilentBefore { set => _silentBefore = value; }
        internal void AllowDevMatchRecap(string matchId) => _devRecapMatches.TryAdd(matchId, 0);

        internal MatchProcessor(IHenrikApi henrikApi, IDiscordNotifier notifier, ILogger<BaseValorantProgram> logger, TimeProvider timeProvider,
            bool outboxEnabled, Counter<long> sendFailures, Histogram<double> recapDelay, PollLoop pollLoop, RecapEmbeds recapEmbeds,
            Func<ConcurrentDictionary<string, BaseValorantUser>> users, Func<bool> usersLoaded, Func<string, BaseValorantUser?> getValorantUser,
            Action<IEnumerable<string>, DateTime, DateTime> persistPollCursor, Func<IReadOnlyCollection<BaseValorantMatch>, Task<bool>> updateCurrentTierAllUsers, int usersPerTick)
        {
            _henrikApi = henrikApi;
            _notifier = notifier;
            Logger = logger;
            _timeProvider = timeProvider;
            _outboxEnabled = outboxEnabled;
            _sendFailures = sendFailures;
            _recapDelay = recapDelay;
            _pollLoop = pollLoop;
            _recapEmbeds = recapEmbeds;
            _users = users;
            _usersLoaded = usersLoaded;
            GetValorantUser = getValorantUser;
            PersistPollCursor = persistPollCursor;
            UpdateCurrentTierAllUsers = updateCurrentTierAllUsers;
            UsersPerTick = usersPerTick;
        }

        internal async Task SendNewMatches(CancellationToken cancellationToken)
        {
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
                        Logger.LogError($"{nameof(BaseValorantProgram.SendScheduledMessage)}: Found 0 match stats for match id - {matchid}. Should never get to this.");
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

        private static bool EndedBeforeActivation(MatchJson match, ValorantUsers user)
        {
            var metadata = match.Metadata;
            return user.Active_since.HasValue && metadata != null && metadata.Game_Start > 0
                && DateTimeOffset.FromUnixTimeSeconds((long)metadata.Game_Start + metadata.Game_Length).UtcDateTime <= user.Active_since.Value;
        }

        internal async Task BackfillAsync(IEnumerable<ValorantUsers> users, CancellationToken cancellationToken)
        {
            if (!_usersLoaded()) return;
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
        internal async Task<ConcurrentDictionary<string, BaseValorantMatch>> UpdateMatchQueueUsers(CancellationToken cancellationToken = default)
        {
            ConcurrentDictionary<string, BaseValorantMatch> userMatchStats = new();
            if (_users().IsEmpty)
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

        private IEnumerable<BaseValorantUser> CheckValorantUsersInMatch(MatchJson? match, HashSet<string>? updatedPuuids)
        {
            if (match == null)
            {
                return [];
            }

            ConcurrentDictionary<string, BaseValorantUser> users = _users();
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

            Logger.LogInformation($"{nameof(BaseValorantProgram.SendScheduledMessage)}: Successfully sending users data for match id {built.Value.matchId}");
        }

    }
}
