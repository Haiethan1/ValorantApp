using Discord;
using Newtonsoft.Json;

namespace ValorantApp.DiscordBot
{
    /// <summary>
    /// Test-mode notifier (see <see cref="AppOptions"/>): appends every embed and status as one JSON line to a file
    /// instead of talking to Discord, so an out-of-process test can read what the bot "posted".
    /// </summary>
    public class JsonLinesNotifier : IDiscordNotifier
    {
        private readonly string _path;
        private readonly object _lock = new();
        private long _nextMessageId;

        public JsonLinesNotifier(string path)
        {
            _path = path;
        }

        public int GuildCount => 1;

        public Task<ulong?> SendEmbedAsync(ulong channelId, string? text, EmbedBuilder embed)
        {
            Embed built = embed.Build();
            Append(new
            {
                type = "embed",
                channelId,
                text,
                title = built.Title,
                description = built.Description,
                url = built.Url,
                color = built.Color.HasValue ? $"#{built.Color.Value.RawValue:X6}" : null,
                thumbnailUrl = built.Thumbnail?.Url,
                imageUrl = built.Image?.Url,
                author = built.Author.HasValue ? new
                {
                    name = built.Author.Value.Name,
                    url = built.Author.Value.Url,
                    iconUrl = built.Author.Value.IconUrl
                } : null,
                footer = built.Footer.HasValue ? new
                {
                    text = built.Footer.Value.Text,
                    iconUrl = built.Footer.Value.IconUrl
                } : null,
                timestampPresence = built.Timestamp.HasValue,
                fields = built.Fields.Select(f => new { name = f.Name, value = f.Value, inline = f.Inline }).ToArray(),
            });
            return Task.FromResult<ulong?>((ulong)Interlocked.Increment(ref _nextMessageId));
        }

        public Task<bool> EditEmbedAsync(ulong channelId, ulong messageId, EmbedBuilder embed) => Task.FromResult(false);

        public Task SetStatusAsync(string text)
        {
            Append(new { type = "status", text });
            return Task.CompletedTask;
        }

        private void Append(object record)
        {
            string line = JsonConvert.SerializeObject(record, Formatting.None) + Environment.NewLine;
            lock (_lock)
            {
                File.AppendAllText(_path, line);
            }
        }
    }
}
