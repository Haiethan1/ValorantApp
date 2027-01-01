using System.Globalization;

namespace ValorantApp.HenrikJson
{
    internal class WireNamed
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Short { get; set; }
        public string? Mode_Type { get; set; }
    }

    internal class WireTier
    {
        public int? Id { get; set; }
        public string? Name { get; set; }
    }

    internal class WirePerson
    {
        public string? Puuid { get; set; }
        public string? Name { get; set; }
        public string? Tag { get; set; }
        public string? Team { get; set; }
        public string? Display => Name == null ? null : Tag == null ? Name : $"{Name}#{Tag}";
    }

    internal class WireMmr
    {
        public WirePerson? Account { get; set; }
        public WireMmrCurrent? Current { get; set; }
        public WireMmrPeak? Peak { get; set; }
    }

    internal class WireMmrCurrent
    {
        public WireTier? Tier { get; set; }
        public int? Rr { get; set; }
        public int? Last_Change { get; set; }
        public int? Elo { get; set; }
        public int? Games_Needed_For_Rating { get; set; }
    }

    internal class WireMmrPeak
    {
        public WireTier? Tier { get; set; }
        public WireNamed? Season { get; set; }
    }

    internal class WireHistory
    {
        public WireHistoryEntry[]? History { get; set; }
    }

    internal class WireHistoryEntry
    {
        public WireTier? Tier { get; set; }
        public string? Match_Id { get; set; }
        public Map? Map { get; set; }
        public WireNamed? Season { get; set; }
        public int Rr { get; set; }
        public int Last_Change { get; set; }
        public int Elo { get; set; }
        public DateTimeOffset? Date { get; set; }
    }

    internal class WireMatch
    {
        public WireMetadata? Metadata { get; set; }
        public WirePlayer[]? Players { get; set; }
        public WireTeam[]? Teams { get; set; }
        public WireRound[]? Rounds { get; set; }
        public WireKill[]? Kills { get; set; }
    }

    internal class WireMetadata
    {
        public string? Match_Id { get; set; }
        public WireNamed? Map { get; set; }
        public string? Game_Version { get; set; }
        public int Game_Length_In_Ms { get; set; }
        public DateTimeOffset? Started_At { get; set; }
        public WireNamed? Queue { get; set; }
        public WireNamed? Season { get; set; }
        public string? Platform { get; set; }
        public string? Region { get; set; }
        public string? Cluster { get; set; }
    }

    internal class WirePlayer
    {
        public string? Puuid { get; set; }
        public string? Name { get; set; }
        public string? Tag { get; set; }
        public string? Team_Id { get; set; }
        public int Account_Level { get; set; }
        public WireNamed? Agent { get; set; }
        public WireTier? Tier { get; set; }
        public WireStats? Stats { get; set; }
        public WireAbilities? Ability_Casts { get; set; }
        public string? Party_Id { get; set; }
        public PlayerBehaviorJson? Behavior { get; set; }
        public PlayerEconomyJson? Economy { get; set; }
    }

    internal class WireStats : PlayerStatsJson
    {
        public WireDamage? Damage { get; set; }
    }

    internal class WireDamage
    {
        public int Dealt { get; set; }
        public int Received { get; set; }
    }

    internal class WireAbilities
    {
        public int? Grenade { get; set; }
        public int? Ability1 { get; set; }
        public int? Ability2 { get; set; }
        public int? Ability_1 { get; set; }
        public int? Ability_2 { get; set; }
        public int? Ultimate { get; set; }
    }

    internal class WireTeam
    {
        public string? Team_Id { get; set; }
        public bool? Won { get; set; }
        public WireTeamRounds? Rounds { get; set; }
    }

    internal class WireTeamRounds
    {
        public int? Won { get; set; }
        public int? Lost { get; set; }
    }

    internal class WireRound
    {
        public int Id { get; set; }
        public string? Winning_Team { get; set; }
        public string? Result { get; set; }
        public WireSpike? Plant { get; set; }
        public WireSpike? Defuse { get; set; }
        public WireRoundPlayer[]? Stats { get; set; }
    }

    internal class WireSpike
    {
        public int? Round_Time_In_Ms { get; set; }
        public string? Site { get; set; }
        public RoundLocationJson? Location { get; set; }
        public WirePerson? Player { get; set; }
        public WireLocation[]? Player_Locations { get; set; }
    }

    internal class WireLocation
    {
        public WirePerson? Player { get; set; }
        public RoundLocationJson? Location { get; set; }
        public double? View_Radians { get; set; }
    }

    internal class WireRoundPlayer
    {
        public WirePerson? Player { get; set; }
        public WireAbilities? Ability_Casts { get; set; }
        public WireRoundStats? Stats { get; set; }
        public WireDamageEvent[]? Damage_Events { get; set; }
        public RoundEconomyJson? Economy { get; set; }
        public bool Was_Afk { get; set; }
        public bool Received_Penalty { get; set; }
        public bool Stayed_In_Spawn { get; set; }
    }

    internal class WireRoundStats
    {
        public int Score { get; set; }
        public int Kills { get; set; }
        public int Headshots { get; set; }
        public int Bodyshots { get; set; }
        public int Legshots { get; set; }
    }

    internal class WireDamageEvent
    {
        public WirePerson? Player { get; set; }
        public int Damage { get; set; }
        public int Bodyshots { get; set; }
        public int Headshots { get; set; }
        public int Legshots { get; set; }
    }

    internal class WireKill
    {
        public int Round { get; set; }
        public int? Time_In_Round_In_Ms { get; set; }
        public int? Time_In_Match_In_Ms { get; set; }
        public WirePerson? Killer { get; set; }
        public WirePerson? Victim { get; set; }
        public WirePerson[]? Assistants { get; set; }
        public RoundLocationJson? Location { get; set; }
        public WireNamed? Weapon { get; set; }
        public bool Secondary_Fire_Mode { get; set; }
        public WireLocation[]? Player_Locations { get; set; }
    }

    internal static class HenrikWireMapper
    {
        private static string? Thumbnail(int? tierId) => tierId > 0
            ? $"https://media.valorant-api.com/competitivetiers/03621f52-342b-cf4e-4f86-9350a49c6d04/{tierId}/smallicon.png"
            : null;

        public static MmrV2Json Mmr(WireMmr w) => new()
        {
            Name = w.Account?.Name,
            Tag = w.Account?.Tag,
            Current_Data = w.Current == null ? null! : new MmrCurrentDataJson
            {
                CurrentTier = w.Current.Tier?.Id ?? 0,
                CurrentTierPatched = w.Current.Tier?.Name,
                Ranking_In_Tier = w.Current.Rr,
                Mmr_Change_To_Last_Game = w.Current.Last_Change,
                Elo = w.Current.Elo,
                Games_Needed_For_Rating = w.Current.Games_Needed_For_Rating,
                Images = w.Current.Tier?.Id > 0 && w.Current.Tier.Name != null
                    ? new MmrImagesJson
                    {
                        Small = Thumbnail(w.Current.Tier.Id)
                    }
                    : null
            },
            Highest_Rank = new MmrHighestRankJson
            {
                Tier = w.Peak?.Tier?.Id,
                Patched_Tier = w.Peak?.Tier?.Name,
                Season = w.Peak?.Season?.Short
            }
        };

        public static MmrHistoryJson History(WireHistoryEntry? h) => new()
        {
            Currenttier = h?.Tier?.Id ?? 0,
            Currenttierpatched = h?.Tier?.Name,
            Images = new Images
            {
                Small = Thumbnail(h?.Tier?.Id)
            },
            Match_id = h?.Match_Id,
            Map = h?.Map,
            Season_id = h?.Season?.Id,
            Ranking_in_tier = h?.Rr ?? 0,
            Mmr_change_to_last_game = h?.Last_Change ?? 0,
            Elo = h?.Elo ?? 0,
            Date = h?.Date?.ToString("O", CultureInfo.InvariantCulture),
            Date_raw = h?.Date?.ToUnixTimeSeconds() ?? 0
        };

        private static PlayerAbilityCastsJson? Abilities(WireAbilities? a) => a == null ? null : new()
        {
            C_Cast = a.Grenade,
            Q_Cast = a.Ability1 ?? a.Ability_1,
            E_Cast = a.Ability2 ?? a.Ability_2,
            X_Cast = a.Ultimate
        };

        private static RoundPlayerLocationOnEventJson[]? Locations(WireLocation[]? locations) =>
            locations?.Where(x => x != null).Select(x => new RoundPlayerLocationOnEventJson
            {
                Player_Puuid = x.Player?.Puuid,
                Player_Display_Name = x.Player?.Display,
                Player_Team = x.Player?.Team,
                Location = x.Location,
                View_Radians = x.View_Radians
            }).ToArray();

        private static RoundPlantedByJson? Person(WirePerson? p) => p == null ? null : new()
        {
            Puuid = p.Puuid,
            Display_Name = p.Display,
            Team = p.Team
        };

        private static PlayerAssetsJson Assets() => new()
        {
            Card = new PlayerAssetsCardJson(),
            Agent = new PlayerAssetsAgentJson()
        };

        private static RoundKillEventsJson Kill(WireKill k) => new()
        {
            Kill_Time_In_Round = k.Time_In_Round_In_Ms,
            Kill_Time_In_Match = k.Time_In_Match_In_Ms,
            Killer_Puuid = k.Killer?.Puuid,
            Killer_Display_Name = k.Killer?.Display,
            Killer_Team = k.Killer?.Team,
            Victim_Puuid = k.Victim?.Puuid,
            Victim_Display_Name = k.Victim?.Display,
            Victim_Team = k.Victim?.Team,
            Victim_Death_Location = k.Location,
            Damage_Weapon_Id = k.Weapon?.Id,
            Damage_Weapon_Name = k.Weapon?.Name,
            Damage_Weapon_Assets = Assets(),
            Secondary_Fire_Mode = k.Secondary_Fire_Mode,
            Player_Locations_On_kill = Locations(k.Player_Locations) ?? [],
            Assistants = k.Assistants?.Where(a => a != null).Select(a => new RoundPlayerStatsAssistantsJson
            {
                Assistant_Puuid = a.Puuid,
                Assistant_Display_Name = a.Display,
                Assistant_Team = a.Team
            }).ToArray() ?? []
        };

        public static MatchJson Match(WireMatch? w)
        {
            if (w?.Metadata == null)
                return new MatchJson
                {
                    Observers = [],
                    Coaches = [],
                    Rounds = []
                };

            var m = w.Metadata;
            var players = (w.Players ?? []).Where(p => p != null).Select(p =>
            {
                var behavior = p.Behavior ?? new PlayerBehaviorJson();
                behavior.Friendly_Fire ??= new PlayerBehaviorFriendlyFireJson();
                var economy = p.Economy ?? new PlayerEconomyJson();
                economy.Spent ??= new PlayerEconomyMoneyJson();
                economy.Loadout_Value ??= new PlayerEconomyMoneyJson();
                return new MatchPlayerJson
                {
                    Puuid = p.Puuid,
                    Name = p.Name,
                    Tag = p.Tag,
                    Team = p.Team_Id,
                    Level = p.Account_Level,
                    Character = p.Agent?.Name,
                    CurrentTier = p.Tier?.Id ?? 0,
                    CurrentTier_Patched = p.Tier?.Name,
                    Stats = p.Stats,
                    Damage_Made = p.Stats?.Damage?.Dealt ?? 0,
                    Damage_Received = p.Stats?.Damage?.Received ?? 0,
                    Ability_Casts = Abilities(p.Ability_Casts),
                    Party_Id = p.Party_Id,
                    Session_Playtime = new PlayerSessionPlaytimeJson(),
                    Assets = Assets(),
                    Platform = new PlayerPlatformJson
                    {
                        OS = new PlayerPlatformOSJson()
                    },
                    Behavior = behavior,
                    Economy = economy
                };
            }).ToArray();

            MatchTeamJson Team(string id)
            {
                var t = w.Teams?.FirstOrDefault(t => string.Equals(t?.Team_Id, id, StringComparison.OrdinalIgnoreCase));
                return new MatchTeamJson
                {
                    Has_Won = t?.Won,
                    Rounds_Won = t?.Rounds?.Won,
                    Rounds_Lost = t?.Rounds?.Lost
                };
            }

            return new MatchJson
            {
                Metadata = new MatchMetadataJson
                {
                    Map = m.Map?.Name,
                    Game_Version = m.Game_Version,
                    Game_Length = m.Game_Length_In_Ms / 1000,
                    Game_Start = (int)(m.Started_At?.ToUnixTimeSeconds() ?? 0),
                    Game_Start_Patched = m.Started_At?.UtcDateTime.ToString("dddd, MMMM dd, yyyy hh:mm tt", CultureInfo.InvariantCulture),
                    Rounds_Played = w.Rounds?.Length ?? 0,
                    Mode = m.Queue?.Name,
                    Mode_Id = m.Queue?.Id,
                    Queue = m.Queue?.Mode_Type,
                    Season_Id = m.Season?.Id,
                    Platform = m.Platform,
                    MatchId = m.Match_Id,
                    Region = m.Region,
                    Cluster = m.Cluster,
                    Premier_Info = new PremierInfoJson()
                },
                Players = new MatchPlayersJson
                {
                    All_Players = players,
                    Red = players.Where(p => string.Equals(p.Team, "Red", StringComparison.OrdinalIgnoreCase)).ToArray(),
                    Blue = players.Where(p => string.Equals(p.Team, "Blue", StringComparison.OrdinalIgnoreCase)).ToArray()
                },
                Observers = [],
                Coaches = [],
                Teams = new MatchTeamsJson
                {
                    Red = Team("Red"),
                    Blue = Team("Blue")
                },
                Rounds = w.Rounds?.Where(r => r != null).Select(r => new MatchRoundsJson
                {
                    Winning_Team = r.Winning_Team,
                    End_Type = r.Result switch
                    {
                        "Elimination" => "Eliminated",
                        "Defuse" => "Bomb defused",
                        "Detonate" => "Bomb detonated",
                        "Surrendered" => "Surrendered",
                        _ when r.Plant == null => "Round timer expired",
                        _ => r.Result
                    },
                    Bomb_Planted = r.Plant != null,
                    Bomb_Defused = r.Defuse != null,
                    Plant_Events = r.Plant == null ? new MatchRoundsPlantEventsJson() : new MatchRoundsPlantEventsJson
                    {
                        Plant_Location = r.Plant.Location,
                        Planted_By = Person(r.Plant.Player),
                        Plant_Site = r.Plant.Site,
                        Plant_Time_In_Round = r.Plant.Round_Time_In_Ms,
                        Player_Locations_On_Plant = Locations(r.Plant.Player_Locations)
                    },
                    Defuse_Events = r.Defuse == null ? new MatchRoundsDefuseEventsJson() : new MatchRoundsDefuseEventsJson
                    {
                        Defuse_Location = r.Defuse.Location,
                        Defused_By = Person(r.Defuse.Player),
                        Defuse_Time_In_Round = r.Defuse.Round_Time_In_Ms,
                        Player_Locations_On_Defuse = Locations(r.Defuse.Player_Locations)
                    },
                    Player_Stats = r.Stats?.Where(s => s != null).Select(s => new MatchRoundPlayerStatsJson
                    {
                        Player_Puuid = s.Player?.Puuid,
                        Player_Display_Name = s.Player?.Display,
                        Player_Team = s.Player?.Team,
                        Ability_Casts = Abilities(s.Ability_Casts),
                        Kills = s.Stats?.Kills ?? 0,
                        Score = s.Stats?.Score ?? 0,
                        Bodyshots = s.Stats?.Bodyshots ?? 0,
                        Headshots = s.Stats?.Headshots ?? 0,
                        Legshots = s.Stats?.Legshots ?? 0,
                        Damage = s.Damage_Events?.Sum(d => d?.Damage ?? 0) ?? 0,
                        Damage_Events = s.Damage_Events?.Where(d => d != null).Select(d => new RoundDamageEventsJson
                        {
                            Receiver_Puuid = d.Player?.Puuid,
                            Receiver_Display_Name = d.Player?.Display,
                            Receiver_Team = d.Player?.Team,
                            Damage = d.Damage,
                            Bodyshots = d.Bodyshots,
                            Headshots = d.Headshots,
                            Legshots = d.Legshots
                        }).ToArray() ?? [],
                        Economy = s.Economy,
                        Was_Afk = s.Was_Afk,
                        Was_Penalized = s.Received_Penalty,
                        Stayed_In_Spawn = s.Stayed_In_Spawn,
                        Kill_Events = (w.Kills ?? [])
                            .Where(k => k?.Killer?.Puuid != null && k.Round == r.Id && k.Killer.Puuid == s.Player?.Puuid)
                            .Select(Kill).ToArray()
                    }).ToArray()
                }).ToArray() ?? []
            };
        }
    }
}
