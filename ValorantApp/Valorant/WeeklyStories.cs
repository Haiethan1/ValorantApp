namespace ValorantApp.Valorant
{
    internal static class WeeklyStories
    {
        internal record Match(string Id, string? Team, bool? Result, bool Competitive);
        internal record Player(string Puuid, string Name, ulong DiscordId, IReadOnlyList<Match> Matches);
        internal record Story(string Kind, string Text, ulong DiscordId, ulong? SecondDiscordId);
        private record Candidate(string Kind, int Score, Player First, Player? Second, string Detail, int Start = -1, int End = -1);

        internal static List<Story> Create(IEnumerable<Player> players, int weekNumber)
        {
            var ordered = players.OrderBy(p => p.Puuid, StringComparer.Ordinal).ToList();
            List<Candidate> candidates = [];
            foreach (Player player in ordered)
            {
                var games = player.Matches.Where(m => m.Competitive).ToList();
                int wins = games.Count(m => m.Result == true);
                if (games.Count >= 8 && wins * 10 < games.Count * 3)
                    candidates.Add(new("Slump", games.Count - wins, player, null, $"{wins}/{games.Count}"));
                List<(bool Result, int Start, int End)> runs = [];
                for (int i = 0; i < games.Count;)
                {
                    if (!games[i].Result.HasValue) { i++; continue; }
                    int start = i;
                    bool result = games[i].Result!.Value;
                    while (i < games.Count && games[i].Result == result) i++;
                    runs.Add((result, start, i - 1));
                }
                foreach (var run in runs)
                {
                    int length = run.End - run.Start + 1;
                    if (length >= 5) candidates.Add(new("Streak", length, player, null, run.Result ? "wins" : "losses", run.Start, run.End));
                }
                for (int i = 1; i < runs.Count; i++)
                {
                    var loss = runs[i - 1]; var win = runs[i];
                    int losses = loss.End - loss.Start + 1, comebackWins = win.End - win.Start + 1;
                    if (!loss.Result && win.Result && loss.End + 1 == win.Start && losses >= 4 && comebackWins >= 3)
                        candidates.Add(new("Comeback", losses + comebackWins, player, null, $"{losses} losses and {comebackWins} wins", loss.Start, win.End));
                }
            }
            for (int i = 0; i < ordered.Count; i++)
                for (int j = i + 1; j < ordered.Count; j++)
                {
                    var first = ordered[i]; var second = ordered[j];
                    static bool Valid(string? team) => string.Equals(team, "Red", StringComparison.OrdinalIgnoreCase) || string.Equals(team, "Blue", StringComparison.OrdinalIgnoreCase);
                    int count = first.Matches.Where(a => Valid(a.Team) && second.Matches.Any(b => b.Id == a.Id && Valid(b.Team) && !string.Equals(a.Team, b.Team, StringComparison.OrdinalIgnoreCase))).Select(m => m.Id).Distinct().Count();
                    if (count >= 2) candidates.Add(new("Rivalry", count, first, second, ""));
                }
            string[] kinds = ["Comeback", "Rivalry", "Streak", "Slump"];
            var sorted = candidates.OrderBy(c => Array.IndexOf(kinds, c.Kind)).ThenByDescending(c => c.Score)
                .ThenBy(c => c.First.Puuid, StringComparer.Ordinal).ThenBy(c => c.Second?.Puuid, StringComparer.Ordinal).ThenBy(c => c.Start).ToList();
            List<Candidate> chosen = [];
            bool Eligible(Candidate c) => c.Kind != "Streak" || !chosen.Any(x => x.Kind == "Comeback" && x.First.Puuid == c.First.Puuid && c.Start >= x.Start && c.End <= x.End);
            foreach (string kind in kinds)
            {
                var candidate = sorted.FirstOrDefault(c => c.Kind == kind && Eligible(c));
                if (candidate != null && chosen.Count < 3) chosen.Add(candidate);
            }
            foreach (var candidate in sorted)
                if (chosen.Count < 3 && !chosen.Contains(candidate) && Eligible(candidate)) chosen.Add(candidate);
            Dictionary<string, int> ordinals = [];
            return chosen.Select(c =>
            {
                int ordinal = ordinals.GetValueOrDefault(c.Kind); ordinals[c.Kind] = ordinal + 1;
                string a = c.First.Name, b = c.Second?.Name ?? "";
                string[] templates = c.Kind switch
                {
                    "Comeback" => [$"{a} bounced back: {c.Detail}.", $"A comeback for {a}: {c.Detail}.", $"{a} turned things around with {c.Detail}."],
                    "Rivalry" => [$"{a} and {b} faced off {c.Score} times.", $"Rivals {a} and {b} met {c.Score} times.", $"{a} versus {b}: {c.Score} meetings this week."],
                    "Streak" => [$"{a} strung together {c.Score} {c.Detail}.", $"{c.Score} straight {c.Detail} for {a}.", $"{a} had a run of {c.Score} {c.Detail}."],
                    _ => [$"{a} went {c.Detail} this week. Better days ahead!", $"A tough week for {a}: {c.Detail} wins.", $"{a} finished {c.Detail}; next week awaits!"]
                };
                return new Story(c.Kind, templates[(int)(((long)weekNumber + ordinal) % templates.Length + templates.Length) % templates.Length], c.First.DiscordId, c.Second?.DiscordId);
            }).ToList();
        }
    }
}
