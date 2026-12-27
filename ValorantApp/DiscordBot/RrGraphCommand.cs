using System.Globalization;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.Valorant;

namespace ValorantApp.DiscordBot
{
    public static class RrGraphCommand
    {
        public static CommandResult Get(ulong discordUserId)
        {
            ValorantUsers? user = ValorantUsersExtension.GetRowDiscordId(discordUserId);
            if (user == null)
                return CommandResult.Error("No Valorant account is linked to you. Use /addme first.");

            List<MatchStats> games = MatchStatsExtension.GetRecentCompetitive(user.Val_puuid, 20);
            List<MatchStats> settled = games.Where(game => !RecapEmbeds.IsRrPending(game, "Competitive")).ToList();
            int pending = games.Count - settled.Count;
            string pendingSummary = pending > 0 ? $" {pending} pending RR left out." : "";
            if (settled.Count < 2)
                return CommandResult.Ok($"Not enough data: need at least 2 competitive games with RR, found {settled.Count}.{pendingSummary}");

            long[] values = CumulativeSeries(settled);
            return CommandResult.Ok($"Net RR change (left is oldest)\n```\n{Chart(values)}\n```\n" +
                $"{settled.Count} games plotted.{pendingSummary} Total: {Signed(values[^1])} | Low: {Signed(values.Min())} | High: {Signed(values.Max())}");
        }

        // Input is newest first, as returned by GetRecentCompetitive; include the starting zero.
        internal static long[] CumulativeSeries(IReadOnlyList<MatchStats> games)
        {
            long[] values = new long[games.Count + 1];
            for (int i = 0; i < games.Count; i++)
                values[i + 1] = values[i] + games[games.Count - 1 - i].Rr_change;
            return values;
        }

        private static string Signed(long value) => value.ToString("+0;-0;0", CultureInfo.InvariantCulture);

        private static string Chart(long[] values)
        {
            const int rows = 9;
            long min = values.Min(), max = values.Max();
            if (min == max) { min--; max++; }
            int[] positions = values.Select(value => (int)Math.Round((max - value) * (rows - 1.0) / (max - min))).ToArray();
            int zeroRow = (int)Math.Round(max * (rows - 1.0) / (max - min));
            int width = Math.Max(Signed(max).Length, Signed(min).Length);
            return string.Join("\n", Enumerable.Range(0, rows).Select(row =>
                (row == zeroRow ? "0" : row == 0 ? Signed(max) : row == rows - 1 ? Signed(min) : "").PadLeft(width) +
                " |" + new string(positions.Select(position => position == row ? '*' : row == zeroRow ? '-' : ' ').ToArray()).TrimEnd()));
        }
    }
}
