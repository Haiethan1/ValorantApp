using Microsoft.Data.Sqlite;

namespace ValorantApp.Database.Tables
{
    public class Outbox
    {
        public const string KindMatchRecap = "match_recap";
        public const string KindRankChange = "rank_change";
        public const string KindDailyReport = "daily_report";
        public const string KindRrUpdate = "rr_update";

        public const string StatusPending = "pending";
        public const string StatusSending = "sending";
        public const string StatusSent = "sent";
        public const string StatusDead = "dead";

        public long Id { get; set; }
        public string Kind { get; set; }
        public ulong Target_channel_id { get; set; }
        public string Payload_json { get; set; }
        public string Dedupe_key { get; set; }
        public string Status { get; set; }
        public int Attempts { get; set; }
        public string Next_attempt_at { get; set; }
        public string? Last_error { get; set; }
        public string Created_at { get; set; }
        public string? Sent_at { get; set; }
        public ulong? Message_id { get; set; }

        public Outbox(
            string kind,
            ulong target_channel_id,
            string payload_json,
            string dedupe_key,
            string status,
            int attempts,
            string next_attempt_at,
            string? last_error,
            string created_at,
            string? sent_at,
            long id = 0,
            ulong? message_id = null)
        {
            Id = id;
            Kind = kind;
            Target_channel_id = target_channel_id;
            Payload_json = payload_json;
            Dedupe_key = dedupe_key;
            Status = status;
            Attempts = attempts;
            Next_attempt_at = next_attempt_at;
            Last_error = last_error;
            Created_at = created_at;
            Sent_at = sent_at;
            Message_id = message_id;
        }

        public static Outbox CreateFromRow(SqliteDataReader reader)
        {
            int lastErrorOrd = reader.GetOrdinal("last_error");
            int sentAtOrd = reader.GetOrdinal("sent_at");
            int messageIdOrd = reader.GetOrdinal("message_id");

            return new Outbox(
                id: reader.GetInt64(reader.GetOrdinal("id")),
                kind: reader.GetString(reader.GetOrdinal("kind")),
                target_channel_id: (ulong)reader.GetInt64(reader.GetOrdinal("target_channel_id")),
                payload_json: reader.GetString(reader.GetOrdinal("payload_json")),
                dedupe_key: reader.GetString(reader.GetOrdinal("dedupe_key")),
                status: reader.GetString(reader.GetOrdinal("status")),
                attempts: reader.GetInt32(reader.GetOrdinal("attempts")),
                next_attempt_at: reader.GetString(reader.GetOrdinal("next_attempt_at")),
                last_error: reader.IsDBNull(lastErrorOrd) ? null : reader.GetString(lastErrorOrd),
                created_at: reader.GetString(reader.GetOrdinal("created_at")),
                sent_at: reader.IsDBNull(sentAtOrd) ? null : reader.GetString(sentAtOrd),
                message_id: reader.IsDBNull(messageIdOrd) ? null : (ulong)reader.GetInt64(messageIdOrd)
            );
        }

        public override string ToString()
        {
            return $"Outbox id={Id}, kind={Kind}, status={Status}, attempts={Attempts}";
        }
    }
}
