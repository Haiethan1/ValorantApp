using Discord;

namespace ValorantApp.DiscordBot
{
    /// <summary>
    /// Outbound Discord operations used by the polling/daily engine. Production uses
    /// <see cref="DiscordNotifier"/>; tests substitute a recording fake.
    /// </summary>
    public interface IDiscordNotifier
    {
        /// <summary>Number of guilds (servers) the bot is in.</summary>
        int GuildCount { get; }

        /// <summary>Posts an embed (and optional text) to a channel. Returns the sent message ID, or null if not sent; the outbox retries it.</summary>
        Task<ulong?> SendEmbedAsync(ulong channelId, string? text, EmbedBuilder embed);

        /// <summary>Edits only the embed of an existing message. Returns false if the channel or message no longer exists.</summary>
        Task<bool> EditEmbedAsync(ulong channelId, ulong messageId, EmbedBuilder embed);

        Task<bool> HasLeftGuildAsync(ulong channelId, ulong userId) => Task.FromResult(false);

        /// <summary>Sets the bot's custom status text.</summary>
        Task SetStatusAsync(string text);
    }
}
