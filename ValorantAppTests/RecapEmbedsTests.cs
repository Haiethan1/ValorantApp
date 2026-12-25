using Discord;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ValorantApp.Database.Tables;
using ValorantApp.Valorant;
using ValorantApp.Valorant.Enums;

namespace ValorantAppTests
{
    [TestClass]
    public class RecapEmbedsTests
    {
        private static readonly NullLogger<BaseValorantProgram> Logger = NullLogger<BaseValorantProgram>.Instance;
        private static RecapEmbeds Builder() => new(Logger);
        private static ValorantUsers User(ulong id = 1) => new("Player", "TAG", "na", $"player{id}", id);

        private static BaseValorantMatch Match(string team = "blue", byte blue = 13, byte red = 8, bool blueWin = true,
            byte? newTier = 6, byte currentTier = 5, ulong id = 1)
        {
            var user = User(id);
            var match = new Matches("match", "Ascent", "competitive", null, 1200, 1000, null, 21, blue, red, 5, 6, blueWin, null);
            var stats = new MatchStats("match", user.Val_puuid, "Ascent", "competitive", 21, "Jett", 18,
                0, 0, 0, 0, 19, 0, 15, 0, 13, 70, 20, 2100, 1000, 0, 0, 0, 0, 0, 0,
                1200, null, false, currentTier, team, newTier);
            return new BaseValorantMatch(stats, match, user, Logger);
        }

        [TestMethod]
        public void Recap_UsesAgentOrMapThumbnailAndMentions()
        {
            var single = Builder().BuildMatchRecapEmbed([Match()])!.Value;
            var multi = Builder().BuildMatchRecapEmbed([Match(), Match(id: 2)])!.Value;
            Assert.AreEqual("<@1>", single.userUpdated);
            Assert.AreEqual("<@1> <@2> ", multi.userUpdated);
            Assert.AreEqual(AgentsExtension.AgentFromString("Jett").ImageURLFromAgent(), single.embed.ThumbnailUrl);
            Assert.AreEqual(MapsExtension.MapFromString("Ascent").ImageUrlFromMap(), multi.embed.ThumbnailUrl);
            Assert.AreEqual(3, multi.embed.Fields.Count);
            Assert.AreEqual("match", single.matchId);
            Assert.AreEqual(2200L, single.matchEndUnix);
            Assert.IsNull(Builder().BuildMatchRecapEmbed([]));
        }

        [DataTestMethod]
        [DataRow("blue", 13, 8, true, true, "13 : 8")]
        [DataRow("red", 13, 8, true, false, "8 : 13")]
        [DataRow("red", 8, 13, false, true, "13 : 8")]
        public void Recap_OrdersRoundsAndSetsWinLossColor(string team, int blue, int red, bool blueWin, bool won, string rounds)
        {
            var embed = Builder().BuildMatchRecapEmbed([Match(team, (byte)blue, (byte)red, blueWin)])!.Value.embed;
            Assert.AreEqual(won ? Color.Green : Color.Red, embed.Color);
            StringAssert.Contains(embed.Fields[1].Value.ToString()!, $"Rounds {rounds}");
        }

        [TestMethod]
        public void Recap_DrawAndPendingRr()
        {
            var embed = Builder().BuildMatchRecapEmbed([Match(blue: 12, red: 12, newTier: null)])!.Value.embed;
            Assert.AreEqual(Color.DarkerGrey, embed.Color);
            StringAssert.Contains(embed.Fields[0].Value.ToString()!, "RR: ⏳ pending");
            StringAssert.Contains(Builder().BuildMatchRecapEmbed([Match()])!.Value.embed.Fields[0].Value.ToString()!, "RR: 18");
        }

        [DataTestMethod]
        [DataRow(5, 6, MemeEmojisEnum.ArrowUp)]
        [DataRow(5, 7, MemeEmojisEnum.ArrowDoubleUp)]
        [DataRow(5, 4, MemeEmojisEnum.ArrowDown)]
        public void RankChange_UsesCorrectArrowAndPreviousTierStats(int previous, int current, MemeEmojisEnum arrow)
        {
            var built = Builder().BuildRankChangeEmbed(User(), previous, current, [Match(), Match(currentTier: 4)]);
            Assert.AreEqual("<@1>", built.userUpdated);
            Assert.AreEqual($"{((RankEmojis)previous).Id()} {arrow.Id()} {((RankEmojis)current).Id()}", built.embed.Description);
            StringAssert.Contains(built.embed.Fields[0].Value.ToString()!, "Matches: 1 | Minutes: 20\nK/D/A: 19/15/13");
        }

        [TestMethod]
        public void RankChange_NoSeasonMatchesHasZeroStats()
        {
            var built = Builder().BuildRankChangeEmbed(User(), 5, 6, []);
            StringAssert.Contains(built.embed.Fields[0].Value.ToString()!, "Matches: 0 | Minutes: 0\nK/D/A: 0/0/0\nHeadshot: 0% | Bodyshot: 0%");
        }
    }
}
