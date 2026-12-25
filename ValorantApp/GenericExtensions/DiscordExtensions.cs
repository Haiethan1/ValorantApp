using Discord;
using Discord.Net;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;
using ValorantApp.GenericUtils;

namespace ValorantApp.GenericExtensions
{
    public static class DiscordExtensions
    {
        public static async Task<ulong> SendMessageAsyncWrapper(this IMessageChannel channel, string? text = null, Embed? embed = null)
        {
            var sent = await channel.SendMessageAsync(text: text, embed: embed);
            await Task.Delay(TimerUtils.QUARTER_SECOND_MS);
            return sent.Id;
        }

        public static async Task<ulong?> CheckChannelAndSendMessageAsync<T>(this DiscordSocketClient client, ulong channelId, string? message, EmbedBuilder embed, ILogger<T> logger)
        {
            IChannel? channel = await client.GetChannelAsync(channelId);
            ulong? id = await SendToResolvedChannelAsync(channel, message, embed);
            if (id is null)
            {
                logger.LogWarning($"{nameof(CheckChannelAndSendMessageAsync)}: Could not find channel {channelId}");
            }
            return id;
        }

        internal static async Task<ulong?> SendToResolvedChannelAsync(IChannel? channel, string? message, EmbedBuilder embed)
        {
            // Not ISocketMessageChannel: on a cache miss the lookup returns a REST channel, which can be posted to.
            if (channel is not IMessageChannel messageChannel) return null;
            return await messageChannel.SendMessageAsyncWrapper(message, embed: embed.Build());
        }

        public static async Task<bool> CheckChannelAndEditEmbedAsync<T>(this DiscordSocketClient client, ulong channelId, ulong messageId, EmbedBuilder embed, ILogger<T> logger)
        {
            IChannel? channel = await client.GetChannelAsync(channelId);
            // Not ISocketMessageChannel: on a cache miss the lookup returns a REST channel, which can be edited too.
            if (channel is not IMessageChannel messageChannel)
            {
                logger.LogWarning($"{nameof(CheckChannelAndEditEmbedAsync)}: Could not find channel {channelId}");
                return false;
            }

            try
            {
                await messageChannel.ModifyMessageAsync(messageId, props => props.Embed = embed.Build());
                return true;
            }
            catch (HttpException ex) when (ex.DiscordCode is DiscordErrorCode.UnknownMessage or DiscordErrorCode.UnknownChannel)
            {
                return false;
            }
        }
    }
}
