namespace ValorantApp.GenericUtils
{
    internal static class TimerUtils
    {
        internal const int HALF_SECOND_MS = 500;
        internal const int QUARTER_SECOND_MS = 250;

        public static TimeSpan TimeSpanUntilUTC(int hourUTC, int minuteUTC, int secondUTC, DateTime? nowUtc = null)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            DateTime target = new(now.Year, now.Month, now.Day, hourUTC, minuteUTC, secondUTC, DateTimeKind.Utc);

            // If it's already at or past 11:00 AM UTC today, schedule for 11:00 AM UTC tomorrow
            if (now >= target)
            {
                target = target.AddDays(1);
            }

            return target - now;
        }

        internal static DateTime NextDailyRunUtc(DateTime nowUtc, DateTime? previousTargetUtc, int hourUTC = 11, int minuteUTC = 0, int secondUTC = 0)
        {
            DateTime reference = previousTargetUtc.HasValue && previousTargetUtc.Value > nowUtc
                ? previousTargetUtc.Value
                : nowUtc;

            DateTime target = new(reference.Year, reference.Month, reference.Day, hourUTC, minuteUTC, secondUTC, DateTimeKind.Utc);
            if (target <= reference)
            {
                target = target.AddDays(1);
            }

            return target;
        }
    }
}
