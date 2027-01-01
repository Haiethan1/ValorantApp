using ValorantApp.HenrikJson;

namespace ValorantApp.Valorant.Helpers
{
    public static class RoundRules
    {
        public static RoundKillEventsJson? OpeningKill(MatchRoundsJson round) =>
            (round.Player_Stats ?? Array.Empty<MatchRoundPlayerStatsJson>())
                .Where(p => p != null)
                .SelectMany(p => p.Kill_Events ?? Array.Empty<RoundKillEventsJson>())
                .Where(k => k != null && k.Kill_Time_In_Round.HasValue && k.Killer_Puuid != k.Victim_Puuid && k.Killer_Team != k.Victim_Team)
                .OrderBy(k => k.Kill_Time_In_Round)
                .FirstOrDefault();

        public static bool? Clutched(MatchRoundsJson round, string? team, string puuid)
        {
            var allKills = (round.Player_Stats ?? []).Where(p => p != null)
                .SelectMany(p => p.Kill_Events ?? []).Where(k => k != null).ToList();
            if (!allKills.Any(k => k.Player_Locations_On_kill is { Length: > 0 })) return null;
            if (string.IsNullOrEmpty(team) || !string.Equals(round.Winning_Team, team, StringComparison.OrdinalIgnoreCase)) return false;
            long cutoff = long.MaxValue;
            if (round.Bomb_Planted == true && round.Plant_Events?.Plant_Time_In_Round is int plant) cutoff = (long)plant + 45000;
            else if (round.Bomb_Planted != true && string.Equals(round.End_Type, "Round timer expired", StringComparison.OrdinalIgnoreCase)) cutoff = 100000;
            if (round.Bomb_Defused == true && round.Defuse_Events?.Defuse_Time_In_Round is int defuse) cutoff = Math.Min(cutoff, defuse);
            var kills = allKills.Where(k => k.Kill_Time_In_Round.HasValue && k.Kill_Time_In_Round.Value <= cutoff)
                .OrderBy(k => k.Kill_Time_In_Round).ToList();
            var victims = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < kills.Count; i++)
            {
                var kill = kills[i];
                if (!string.IsNullOrEmpty(kill.Victim_Puuid)) victims.Add(kill.Victim_Puuid);
                var locations = kill.Player_Locations_On_kill ?? [];
                if (!locations.Any(p => string.Equals(p.Player_Puuid, puuid, StringComparison.OrdinalIgnoreCase))) continue;
                bool teammate = locations.Any(p => !string.Equals(p.Player_Puuid, puuid, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.Player_Team, team, StringComparison.OrdinalIgnoreCase));
                if (!teammate)
                    teammate = kills.Skip(i + 1).Any(k =>
                        (!string.IsNullOrEmpty(k.Victim_Puuid) && !victims.Contains(k.Victim_Puuid)
                            && !string.Equals(k.Victim_Puuid, puuid, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(k.Victim_Team, team, StringComparison.OrdinalIgnoreCase))
                        || (k.Player_Locations_On_kill ?? []).Any(p => !string.IsNullOrEmpty(p.Player_Puuid)
                            && !victims.Contains(p.Player_Puuid) && !string.Equals(p.Player_Puuid, puuid, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(p.Player_Team, team, StringComparison.OrdinalIgnoreCase)));
                if (!teammate && locations.Count(p => !string.IsNullOrEmpty(p.Player_Team)
                    && !string.Equals(p.Player_Team, team, StringComparison.OrdinalIgnoreCase)) >= 2)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
