using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using ValorantApp.Valorant.Helpers;

namespace ValorantAppTests
{
    [TestClass]
    public class EpisodeActTests
    {
        [TestMethod]
        public void GetEpisodeActInfo_KnownKeys_ReturnsExpected()
        {
            var e1a1 = EpisodeActExtension.GetEpisodeActInfo("E1A1");
            Assert.IsNotNull(e1a1);
            Assert.AreEqual(1, e1a1.Episode);
            Assert.AreEqual(1, e1a1.Act);
            Assert.AreEqual(new DateTime(2020, 6, 1, 7, 0, 0, DateTimeKind.Utc), e1a1.StartDate);
            Assert.AreEqual(new DateTime(2020, 8, 4, 0, 0, 0, DateTimeKind.Utc), e1a1.EndDate);

            // #144: acts since 2025 carry their own number and real (valorant-api.com) end dates.
            var e25a2 = EpisodeActExtension.GetEpisodeActInfo("E25A2");
            Assert.IsNotNull(e25a2);
            Assert.AreEqual(25, e25a2.Episode);
            Assert.AreEqual(2, e25a2.Act);
            Assert.AreEqual(new DateTime(2025, 4, 30, 0, 0, 0, DateTimeKind.Utc), e25a2.EndDate);

            var e25a3 = EpisodeActExtension.GetEpisodeActInfo("E25A3");
            Assert.IsNotNull(e25a3);
            Assert.AreEqual(3, e25a3.Act);

            var e26a6 = EpisodeActExtension.GetEpisodeActInfo("E26A6");
            Assert.IsNotNull(e26a6);
            Assert.AreEqual(26, e26a6.Episode);
            Assert.AreEqual(6, e26a6.Act);
            Assert.AreEqual(new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc), e26a6.StartDate);
            Assert.AreEqual(new DateTime(2027, 1, 6, 0, 0, 0, DateTimeKind.Utc), e26a6.EndDate);
        }

        [TestMethod]
        public void GetEpisodeActInfo_UnknownOrEmpty_ReturnsNull()
        {
            Assert.IsNull(EpisodeActExtension.GetEpisodeActInfo("Unknown"));
            Assert.IsNull(EpisodeActExtension.GetEpisodeActInfo(""));
        }

        [TestMethod]
        public void GetEpisodeActInfo_NullInput_ReturnsNull()
        {
            Assert.IsNull(EpisodeActExtension.GetEpisodeActInfo(null));
        }

        [TestMethod]
        public void Table_ActsAreContiguousFromE25A1ToTheEnd()
        {
            // Within 2025-2027 each act starts when the previous one ends, and acts are numbered 1-6 per year.
            DateTime previousEnd = EpisodeActExtension.GetEpisodeActInfo("E25A1")!.StartDate;
            foreach (int episode in new[] { 25, 26, 27 })
            {
                for (int act = 1; act <= 6; act++)
                {
                    var info = EpisodeActExtension.GetEpisodeActInfo($"E{episode}A{act}");
                    Assert.IsNotNull(info, $"E{episode}A{act}");
                    Assert.AreEqual(episode, info.Episode);
                    Assert.AreEqual(act, info.Act);
                    Assert.AreEqual(previousEnd, info.StartDate, $"E{episode}A{act} must start where the previous act ended");
                    Assert.IsTrue(info.EndDate > info.StartDate);
                    previousEnd = info.EndDate;
                }
            }
        }

        [TestMethod]
        public void GetStartAndEndDates_ValidAndInvertedRanges_Handled()
        {
            var e1a1 = EpisodeActExtension.GetEpisodeActInfo("E1A1")!;
            var e1a2 = EpisodeActExtension.GetEpisodeActInfo("E1A2")!;

            var (validStart, validEnd) = EpisodeActExtension.GetStartAndEndDates(e1a1, e1a2);
            Assert.AreEqual(e1a1.StartDate, validStart);
            Assert.AreEqual(e1a2.EndDate, validEnd);

            var (fallbackStart, fallbackEnd) = EpisodeActExtension.GetStartAndEndDates(e1a2, e1a1);
            Assert.AreEqual(e1a1.StartDate, fallbackStart);
            Assert.IsTrue(
                Math.Abs((DateTime.UtcNow - fallbackEnd).TotalSeconds) < 5,
                $"Expected fallbackEnd ({fallbackEnd:O}) to be within 5s of UTC now.");
        }

        [DataTestMethod]
        [DataRow(2020, 6, 1, 7, 1, 1)]      // E1A1 start boundary
        [DataRow(2020, 7, 1, 0, 1, 1)]      // Inside E1A1
        [DataRow(2020, 8, 4, 0, 1, 2)]      // E1A2 start boundary / E1A1 end boundary
        [DataRow(2024, 2, 1, 0, 8, 1)]      // Inside E8A1
        public void GetEpisodeActInfosForDate_StandardDates_ReturnsCorrectAct(
            int year, int month, int day, int hour, int expectedEpisode, int expectedAct)
        {
            var date = new DateTime(year, month, day, hour, 0, 0, DateTimeKind.Utc);
            var act = EpisodeActExtension.GetEpisodeActInfosForDate(date);
            Assert.AreEqual(expectedEpisode, act.Episode);
            Assert.AreEqual(expectedAct, act.Act);
        }

        [TestMethod]
        public void GetEpisodeActInfosForDate_OutsideTheTable_ReturnsNull()
        {
            // #144: no more falling back to the last entry for dates before the first act, in a gap, or after the last act.
            Assert.IsNull(EpisodeActExtension.GetEpisodeActInfosForDate(new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
            Assert.IsNull(EpisodeActExtension.GetEpisodeActInfosForDate(new DateTime(2025, 1, 7, 12, 0, 0, DateTimeKind.Utc))); // gap between E9A3 and E25A1
            Assert.IsNull(EpisodeActExtension.GetEpisodeActInfosForDate(new DateTime(2035, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        }

        [DataTestMethod]
        [DataRow(2025, 3, 5, 25, 2)]      // E25A2 start boundary
        [DataRow(2026, 6, 1, 26, 3)]      // used to resolve to E25A2 with Act = 1 (2030 end date)
        [DataRow(2026, 12, 15, 26, 6)]    // today when this was written
        [DataRow(2027, 1, 6, 27, 1)]      // E26A6 end boundary is E27A1 start
        public void GetEpisodeActInfosForDate_CurrentActs_ReturnsTheRightAct(int year, int month, int day, int expectedEpisode, int expectedAct)
        {
            var act = EpisodeActExtension.GetEpisodeActInfosForDate(new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc));
            Assert.IsNotNull(act);
            Assert.AreEqual(expectedEpisode, act.Episode);
            Assert.AreEqual(expectedAct, act.Act);
        }

        [DataTestMethod]
        [DataRow(2020, 8, 4, 0, 1, 1)]       // E1A1 exact end date
        [DataRow(2020, 8, 4, 18, 1, 1)]      // E1A1 end date with non-zero time (truncated to midnight)
        [DataRow(2024, 1, 9, 0, 7, 3)]       // E7A3 exact end date
        [DataRow(2026, 6, 24, 0, 26, 3)]     // #144: act-end reports work again after E25A1 (they never matched the 2030 end dates)
        [DataRow(2027, 1, 6, 0, 26, 6)]      // end of the 2026 episode
        public void GetEpisodeActInfosForEndDate_MatchingEndDates_ReturnsExpected(
            int year, int month, int day, int hour, int expectedEpisode, int expectedAct)
        {
            var date = new DateTime(year, month, day, hour, 0, 0, DateTimeKind.Utc);
            var act = EpisodeActExtension.GetEpisodeActInfosForEndDate(date);
            Assert.IsNotNull(act);
            Assert.AreEqual(expectedEpisode, act.Episode);
            Assert.AreEqual(expectedAct, act.Act);
        }

        [DataTestMethod]
        [DataRow(2020, 8, 5)]  // Non-matching day
        [DataRow(2019, 1, 1)]  // Before table
        [DataRow(2035, 1, 1)]  // After table
        public void GetEpisodeActInfosForEndDate_NonMatchingDates_ReturnsNull(int year, int month, int day)
        {
            var date = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);
            Assert.IsNull(EpisodeActExtension.GetEpisodeActInfosForEndDate(date));
        }
    }
}
