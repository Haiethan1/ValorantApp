using Newtonsoft.Json;

namespace ValorantApp.DiscordBot
{
    /// <summary>
    /// Payload stored in <c>outbox.payload_json</c> for <c>rr_update</c> rows that edit recap embeds once RR arrives.
    /// </summary>
    public sealed class RrUpdatePayload
    {
        public string MatchId { get; set; } = string.Empty;
        public List<string> PendingPlayers { get; set; } = new();
        public List<string> SuppressRankNoticePlayers { get; set; } = new();
        public List<RrUpdateRecapTarget> Recaps { get; set; } = new();

        public string ToJson() => JsonConvert.SerializeObject(this, Formatting.None);

        public static RrUpdatePayload? FromJson(string json) => JsonConvert.DeserializeObject<RrUpdatePayload>(json);
    }

    public sealed class RrUpdateRecapTarget
    {
        public string DedupeKey { get; set; } = string.Empty;
        public List<string> Players { get; set; } = new();
    }
}
