using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ValorantApp.Database.Tables
{
    public class ValorantUsers
    {
        public string Val_username { get; set; }
        public string Val_tagname { get; set; }
        public string Val_affinity { get; set; }
        public string Val_puuid { get; set; }
        public ulong Disc_id { get; set; }
        public DateTime? Next_poll_at { get; set; }
        public DateTime? Last_polled_at { get; set; }
        public bool Is_active { get; set; }
        public bool Is_main { get; set; }
        public DateTime? Expires_at { get; set; }
        public DateTime? Active_since { get; set; }

        public ValorantUsers(
            string val_username,
            string val_tagname,
            string val_affinity,
            string val_puuid,
            ulong disc_id,
            DateTime? next_poll_at = null,
            DateTime? last_polled_at = null,
            bool is_active = true,
            bool is_main = true,
            DateTime? expires_at = null,
            DateTime? active_since = null)
        {
            Val_username = val_username;
            Val_tagname = val_tagname;
            Val_affinity = val_affinity;
            Val_puuid = val_puuid;
            Disc_id = disc_id;
            Next_poll_at = next_poll_at;
            Last_polled_at = last_polled_at;
            Is_active = is_active;
            Is_main = is_main;
            Expires_at = expires_at;
            Active_since = active_since;
        }

        public static ValorantUsers CreateFromRow(SqliteDataReader reader)
        {
            int nextPollOrdinal = reader.GetOrdinal("next_poll_at");
            int lastPolledOrdinal = reader.GetOrdinal("last_polled_at");
            int expiresOrdinal = reader.GetOrdinal("expires_at");
            int activeSinceOrdinal = reader.GetOrdinal("active_since");

            return new ValorantUsers(
                val_username: reader.GetString(reader.GetOrdinal("val_username")),
                val_tagname: reader.GetString(reader.GetOrdinal("val_tagname")),
                val_affinity: reader.GetString(reader.GetOrdinal("val_affinity")),
                val_puuid: reader.GetString(reader.GetOrdinal("val_puuid")),
                disc_id: (ulong)reader.GetInt64(reader.GetOrdinal("disc_id")),
                next_poll_at: reader.IsDBNull(nextPollOrdinal) ? null : ParseUtc(reader.GetString(nextPollOrdinal)),
                last_polled_at: reader.IsDBNull(lastPolledOrdinal) ? null : ParseUtc(reader.GetString(lastPolledOrdinal)),
                is_active: reader.GetBoolean(reader.GetOrdinal("is_active")),
                is_main: reader.GetBoolean(reader.GetOrdinal("is_main")),
                expires_at: reader.IsDBNull(expiresOrdinal) ? null : ParseUtc(reader.GetString(expiresOrdinal)),
                active_since: reader.IsDBNull(activeSinceOrdinal) ? null : ParseUtc(reader.GetString(activeSinceOrdinal))
                );
        }

        private static DateTime ParseUtc(string value)
        {
            return DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        }

        public override string ToString()
        {
            return $"Valorant User: username={Val_username}, tagname={Val_tagname}, puuid={Val_puuid}, discord ID={Disc_id}";
        }
    }
}
