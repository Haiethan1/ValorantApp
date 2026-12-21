using Discord;
using Newtonsoft.Json;

namespace ValorantApp.DiscordBot
{
    /// <summary>
    /// Self-contained Discord embed payload stored in <c>outbox.payload_json</c> so the dispatcher
    /// can send messages without live database lookups.
    /// </summary>
    // Author, Footer, and Timestamp are not carried because recap, rank and report embeds do not use them.
    public sealed class OutboxEmbedPayload
    {
        public string? Text { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Url { get; set; }
        public uint? Color { get; set; }
        public string? ThumbnailUrl { get; set; }
        public string? ImageUrl { get; set; }
        public List<OutboxEmbedField> Fields { get; set; } = new();
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public long? MatchEndUnix { get; set; }

        public static OutboxEmbedPayload FromEmbedBuilder(string? text, EmbedBuilder builder)
        {
            Embed built = builder.Build();
            OutboxEmbedPayload payload = new()
            {
                Text = text,
                Title = built.Title,
                Description = built.Description,
                Url = built.Url,
                Color = built.Color?.RawValue,
                ThumbnailUrl = built.Thumbnail?.Url,
                ImageUrl = built.Image?.Url,
            };

            foreach (EmbedField field in built.Fields)
            {
                payload.Fields.Add(new OutboxEmbedField
                {
                    Name = field.Name,
                    Value = field.Value,
                    Inline = field.Inline,
                });
            }

            return payload;
        }

        public string ToJson() => JsonConvert.SerializeObject(this, Formatting.None);

        public static OutboxEmbedPayload? FromJson(string json) => JsonConvert.DeserializeObject<OutboxEmbedPayload>(json);

        public EmbedBuilder ToEmbedBuilder()
        {
            EmbedBuilder builder = new();
            if (Title != null) builder.WithTitle(Title);
            if (Description != null) builder.WithDescription(Description);
            if (Url != null) builder.WithUrl(Url);
            if (Color.HasValue) builder.WithColor(new Color(Color.Value));
            if (ThumbnailUrl != null) builder.WithThumbnailUrl(ThumbnailUrl);
            if (ImageUrl != null) builder.WithImageUrl(ImageUrl);

            foreach (OutboxEmbedField field in Fields)
            {
                builder.AddField(field.Name, field.Value, field.Inline);
            }

            return builder;
        }
    }

    public sealed class OutboxEmbedField
    {
        public string Name { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public bool Inline { get; set; }
    }
}
