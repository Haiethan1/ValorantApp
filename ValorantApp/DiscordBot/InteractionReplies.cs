using Discord;

namespace ValorantApp.DiscordBot
{
    /// <summary>
    /// Replies that work whether or not the command already acknowledged ("deferred") the interaction.
    /// Discord drops an interaction that is not acknowledged within 3 seconds (#198), so slow commands defer first
    /// and everything after that has to be a follow-up.
    /// </summary>
    public static class InteractionReplies
    {
        public static Task SendAsync(IDiscordInteraction interaction, string? text = null, Embed? embed = null, MessageComponent? components = null) =>
            interaction.HasResponded
                ? interaction.FollowupAsync(text: text, embed: embed, components: components)
                : interaction.RespondAsync(text: text, embed: embed, components: components);

        /// <summary>Tells the user a command failed. Without this a deferred command would sit on "thinking..." forever.</summary>
        public static Task SendFailureAsync(IDiscordInteraction interaction) =>
            interaction.HasResponded
                ? interaction.FollowupAsync(text: "Something went wrong running that command. Check whether it took effect before trying again.", ephemeral: true)
                : interaction.RespondAsync(text: "Something went wrong running that command.", ephemeral: true);
    }
}
