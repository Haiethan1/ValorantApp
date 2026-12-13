using Discord;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System.Linq;
using System.Threading.Tasks;
using ValorantApp.DiscordBot;

namespace ValorantAppTests
{
    // #198: a command that deferred must reply with a follow-up (a second RespondAsync throws), one that did not must respond.
    [TestClass]
    public class InteractionRepliesTests
    {
        private static string[] Calls(Mock<IDiscordInteraction> m) =>
            m.Invocations.Where(i => i.Method.Name is "RespondAsync" or "FollowupAsync").Select(i => i.Method.Name).ToArray();

        [TestMethod]
        public async Task Send_AfterDefer_UsesFollowup()
        {
            var interaction = new Mock<IDiscordInteraction>();
            interaction.SetupGet(x => x.HasResponded).Returns(true);

            await InteractionReplies.SendAsync(interaction.Object, text: "hi");

            CollectionAssert.AreEqual(new[] { "FollowupAsync" }, Calls(interaction));
        }

        [TestMethod]
        public async Task Send_BeforeDefer_UsesRespond()
        {
            var interaction = new Mock<IDiscordInteraction>();
            interaction.SetupGet(x => x.HasResponded).Returns(false);

            await InteractionReplies.SendAsync(interaction.Object, text: "hi");

            CollectionAssert.AreEqual(new[] { "RespondAsync" }, Calls(interaction));
        }

        [TestMethod]
        public async Task SendFailure_AfterDefer_FollowsUpPrivately()
        {
            var interaction = new Mock<IDiscordInteraction>();
            interaction.SetupGet(x => x.HasResponded).Returns(true);

            await InteractionReplies.SendFailureAsync(interaction.Object);

            CollectionAssert.AreEqual(new[] { "FollowupAsync" }, Calls(interaction));
            Assert.IsTrue(interaction.Invocations.Single(i => i.Method.Name == "FollowupAsync").Arguments.Contains(true), "The failure notice must be ephemeral");
        }
    }
}
