using Discord;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ValorantApp.DiscordBot;

namespace ValorantAppTests
{
    /// <summary>Test fake for <see cref="IDiscordNotifier"/>: records everything instead of talking to Discord.</summary>
    public class RecordingNotifier : IDiscordNotifier
    {
        public record SentEmbed(ulong ChannelId, string? Text, Embed Embed);
        public record EditedEmbed(ulong ChannelId, ulong MessageId, Embed Embed);

        private long _nextMessageId;

        public List<SentEmbed> Sent { get; } = new();
        public List<ulong> SentMessageIds { get; } = new();
        public List<EditedEmbed> Edits { get; } = new();
        public List<string> Statuses { get; } = new();
        public Func<ulong, ulong, EmbedBuilder, Task<bool>>? OnEdit { get; set; }

        public int GuildCount { get; set; } = 1;

        public Task<ulong?> SendEmbedAsync(ulong channelId, string? text, EmbedBuilder embed)
        {
            ulong messageId = (ulong)Interlocked.Increment(ref _nextMessageId);
            Sent.Add(new SentEmbed(channelId, text, embed.Build()));
            SentMessageIds.Add(messageId);
            return Task.FromResult<ulong?>(messageId);
        }

        public async Task<bool> EditEmbedAsync(ulong channelId, ulong messageId, EmbedBuilder embed)
        {
            bool ok = OnEdit == null || await OnEdit(channelId, messageId, embed);
            Edits.Add(new EditedEmbed(channelId, messageId, embed.Build()));
            return ok;
        }

        public Task SetStatusAsync(string text)
        {
            Statuses.Add(text);
            return Task.CompletedTask;
        }
    }
}
