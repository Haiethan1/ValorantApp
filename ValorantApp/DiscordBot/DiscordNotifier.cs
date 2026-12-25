using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;
using ValorantApp.GenericExtensions;

namespace ValorantApp.DiscordBot
{
    /// <summary>Real implementation backed by the Discord gateway client.</summary>
    public class DiscordNotifier : IDiscordNotifier
    {
        private readonly DiscordSocketClient _client;
        private readonly ILogger<DiscordNotifier> _logger;

        public DiscordNotifier(DiscordSocketClient client, ILogger<DiscordNotifier> logger)
        {
            _client = client;
            _logger = logger;
        }

        public int GuildCount => _client.Guilds.Count;

        public Task<ulong?> SendEmbedAsync(ulong channelId, string? text, EmbedBuilder embed)
        {
            return _client.CheckChannelAndSendMessageAsync(channelId, text, embed, _logger);
        }

        public Task<bool> EditEmbedAsync(ulong channelId, ulong messageId, EmbedBuilder embed)
        {
            return _client.CheckChannelAndEditEmbedAsync(channelId, messageId, embed, _logger);
        }

        public async Task<bool> HasLeftGuildAsync(ulong channelId, ulong userId)
        {
            try
            {
                var channel = await _client.GetChannelAsync(channelId) as IGuildChannel;
                var guild = channel == null ? null : _client.GetGuild(channel.GuildId);
                if (guild == null || !((IGuild)guild).Available) return false;
                return await HasLeftGuildAsync(guild, userId,
                    async (guildId, id) => await _client.Rest.GetGuildUserAsync(guildId, id), _logger);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Guild membership lookup failed.");
                return false;
            }
        }

        internal static async Task<bool> HasLeftGuildAsync(IGuild? guild, ulong userId,
            Func<ulong, ulong, Task<IGuildUser?>> lookup, ILogger logger)
        {
            if (guild == null) return false;
            try
            {
                return await lookup(guild.Id, userId) == null;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Guild membership lookup failed.");
                return false;
            }
        }

        public Task SetStatusAsync(string text)
        {
            return _client.SetGameAsync(text, type: ActivityType.CustomStatus);
        }
    }
}
