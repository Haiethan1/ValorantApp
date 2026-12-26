using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.DiscordBot;
using ValorantApp.HenrikJson;

namespace ValorantApp.Valorant
{
    internal class RrUpdates
    {
        private readonly IDiscordNotifier _notifier;
        private readonly ILogger<BaseValorantProgram> Logger;
        private readonly TimeProvider _timeProvider;
        private readonly Func<ConcurrentDictionary<string, BaseValorantUser>> _users;
        private readonly Func<Matches, MatchStats, BaseValorantUser, int, int, Task> SendOrEnqueueRankChangeAsync;
        private DateTime NowUtc => _timeProvider.GetUtcNow().UtcDateTime;
        internal TimeSpan RrUpdateMmrBudget { get; set; } = TimeSpan.FromSeconds(15);

        internal RrUpdates(IDiscordNotifier notifier, ILogger<BaseValorantProgram> logger, TimeProvider timeProvider,
            Func<ConcurrentDictionary<string, BaseValorantUser>> users,
            Func<Matches, MatchStats, BaseValorantUser, int, int, Task> sendOrEnqueueRankChangeAsync)
        {
            _notifier = notifier;
            Logger = logger;
            _timeProvider = timeProvider;
            _users = users;
            SendOrEnqueueRankChangeAsync = sendOrEnqueueRankChangeAsync;
        }

        internal async Task<bool> ProcessRrUpdateAsync(Outbox row, RrUpdatePayload payload, CancellationToken ct)
        {
            Matches? match = MatchesExtension.GetRow(payload.MatchId);
            if (match == null)
            {
                return true;
            }

            using CancellationTokenSource mmrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            mmrCts.CancelAfter(RrUpdateMmrBudget);

            bool allResolved = true;
            Dictionary<string, MatchStats> currentStatsByPuuid = new();

            // Start at a different player each attempt, so one that always hangs can't use up the budget for the rest.
            int start = row.Attempts % Math.Max(1, payload.PendingPlayers.Count);
            foreach (string puuid in payload.PendingPlayers.Skip(start).Concat(payload.PendingPlayers.Take(start)))
            {
                MatchStats? stats = MatchStatsExtension.GetRow(payload.MatchId, puuid);
                if (stats == null)
                {
                    continue;
                }

                if (RecapEmbeds.IsRrPending(stats, match.Mode))
                {
                    ct.ThrowIfCancellationRequested();
                    if (mmrCts.IsCancellationRequested || !_users().TryGetValue(puuid, out BaseValorantUser? user))
                    {
                        allResolved = false;
                        currentStatsByPuuid[puuid] = stats;
                        continue;
                    }

                    MmrHistoryJson? mmr;
                    try
                    {
                        mmr = await user.GetMatchMMR(payload.MatchId, mmrCts.Token);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        allResolved = false;
                        Logger.LogInformation($"rr_update MMR fetch failed for match {payload.MatchId} ({ex.GetType().Name}).");
                        currentStatsByPuuid[puuid] = stats;
                        continue;
                    }

                    if (mmr == null || mmr.Currenttier == 0)
                    {
                        allResolved = false;
                        currentStatsByPuuid[puuid] = stats;
                        continue;
                    }

                    MatchStatsExtension.UpdateRrAndTier(payload.MatchId, puuid, mmr.Mmr_change_to_last_game, (byte)mmr.Currenttier);
                    stats = MatchStatsExtension.GetRow(payload.MatchId, puuid) ?? stats;
                }

                currentStatsByPuuid[puuid] = stats;
            }

            foreach (string puuid in payload.PendingPlayers)
            {
                if (!currentStatsByPuuid.TryGetValue(puuid, out MatchStats? stats)
                    || payload.SuppressRankNoticePlayers.Contains(puuid)
                    || RecapEmbeds.IsRrPending(stats, match.Mode)
                    || stats.Current_Tier == stats.New_Tier
                    || (stats.Current_Tier ?? 0) == 0
                    || (stats.New_Tier ?? 0) == 0)
                {
                    continue;
                }

                // Retries of this row come back here; skip a notice that is already queued for every channel.
                if (_users().TryGetValue(puuid, out BaseValorantUser? trackedUser)
                    && !trackedUser.ChannelIds.All(c => OutboxExtension.GetByDedupeKey(BaseValorantProgram.RankChangeKey(payload.MatchId, puuid, c)) != null))
                {
                    await SendOrEnqueueRankChangeAsync(match, stats, trackedUser, stats.Current_Tier!.Value, stats.New_Tier!.Value);
                }
            }

            DateTime now = NowUtc;
            DateTime createdAtUtc = DateTime.TryParse(
                row.Created_at,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out DateTime parsedCreatedAt)
                ? parsedCreatedAt
                : now;
            bool unavailable = now - createdAtUtc >= OutboxDispatcher.RrUpdateUnavailableAfter;
            bool anyEditFailed = false;

            foreach (RrUpdateRecapTarget recapTarget in payload.Recaps)
            {
                Outbox? recapRow = OutboxExtension.GetByDedupeKey(recapTarget.DedupeKey);
                if (recapRow == null || recapRow.Status == Outbox.StatusDead)
                {
                    continue;
                }

                OutboxEmbedPayload? embedPayload = OutboxEmbedPayload.FromJson(recapRow.Payload_json);
                if (embedPayload == null)
                {
                    continue;
                }

                bool changed = false;
                for (int i = 0; i < recapTarget.Players.Count && i < embedPayload.Fields.Count; i++)
                {
                    string playerPuuid = recapTarget.Players[i];
                    if (!currentStatsByPuuid.TryGetValue(playerPuuid, out MatchStats? stats))
                    {
                        stats = MatchStatsExtension.GetRow(payload.MatchId, playerPuuid);
                        if (stats == null)
                        {
                            continue;
                        }
                    }

                    string fieldValue = embedPayload.Fields[i].Value;
                    int rrIdx = fieldValue.LastIndexOf("RR: ", StringComparison.Ordinal);
                    if (rrIdx < 0)
                    {
                        continue;
                    }

                    string updatedValue = fieldValue[..(rrIdx + 4)] + RecapEmbeds.RrText(stats, match.Mode, unavailable);
                    if (updatedValue != fieldValue)
                    {
                        embedPayload.Fields[i].Value = updatedValue;
                        changed = true;
                    }
                }

                if (!changed)
                {
                    continue;
                }

                string updatedJson = embedPayload.ToJson();
                if (recapRow.Status == Outbox.StatusSent && recapRow.Message_id is ulong messageId)
                {
                    try
                    {
                        OutboxEmbedPayload? filtered = await embedPayload.FilterDepartedAsync(recapRow.Target_channel_id, _notifier);
                        if (filtered != null)
                            await _notifier.EditEmbedAsync(recapRow.Target_channel_id, messageId, filtered.ToEmbedBuilder());
                        OutboxExtension.UpdatePayload(recapRow.Id, updatedJson);
                    }
                    catch (Exception ex) when (OutboxDispatcher.IsNonRetryable(ex))
                    {
                        OutboxExtension.UpdatePayload(recapRow.Id, updatedJson);
                    }
                    catch (Exception ex)
                    {
                        anyEditFailed = true;
                        Logger.LogInformation($"rr_update embed edit deferred for outbox row {recapRow.Id} ({ex.GetType().Name}).");
                    }
                }
                else
                {
                    OutboxExtension.UpdatePayload(recapRow.Id, updatedJson);
                }
            }

            return allResolved && !anyEditFailed;
        }

    }
}
