using System.ComponentModel;

namespace ValorantApp.Valorant.Enums
{
    public enum Modes
    {
        [Description("Competitive")]
        Competitive,

        [Description("Unrated")]
        Unrated,

        [Description("CustomGame")]
        CustomGame,

        [Description("Deathmatch")]
        Deathmatch,

        [Description("Escalation")]
        Escalation,

        [Description("TeamDeathmatch")]
        TeamDeathmatch,

        [Description("NewMap")]
        NewMap,

        [Description("Replication")]
        Replication,

        [Description("SnowBallFight")]
        SnowBallFight,

        [Description("Spikerush")]
        Spikerush,

        [Description("SwiftPlay")]
        SwiftPlay,

        [Description("Premier")]
        Premier,

        [Description("Gauntlet: Glitched")]
        GauntletGlitched,


        [Description("Unknown")]
        Unknown,
    }

    public static class ModesExtension
    {
        public static Modes ModeFromString(string str)
        {
            switch (str.ToLower().Replace(" ", ""))
            {
                case "competitive":
                    return Modes.Competitive;
                case "unrated":
                    return Modes.Unrated;
                case "customgame":
                    return Modes.CustomGame;
                case "deathmatch":
                    return Modes.Deathmatch;
                case "escalation":
                    return Modes.Escalation;
                case "teamdeathmatch":
                    return Modes.TeamDeathmatch;
                case "newmap":
                    return Modes.NewMap;
                case "replication":
                    return Modes.Replication;
                case "snowballfight":
                    return Modes.SnowBallFight;
                case "spikerush":
                    return Modes.Spikerush;
                case "swiftplay":
                    return Modes.SwiftPlay;
                case "premier":
                    return Modes.Premier;
                case "gauntlet:glitched":
                    return Modes.GauntletGlitched;
                default:
                    return Modes.Unknown;
            }
        }

        public static string StringFromMode(this Modes mode)
        {
            switch (mode)
            {
                case Modes.Competitive:
                    return "Competitive";
                case Modes.Unrated:
                    return "Unrated";
                case Modes.CustomGame:
                    return "CustomGame";
                case Modes.Deathmatch:
                    return "Deathmatch";
                case Modes.Escalation:
                    return "Escalation";
                case Modes.TeamDeathmatch:
                    return "TeamDeathmatch";
                case Modes.NewMap:
                    return "NewMap";
                case Modes.Replication:
                    return "Replication";
                case Modes.SnowBallFight:
                    return "SnowBallFight";
                case Modes.Spikerush:
                    return "Spikerush";
                case Modes.SwiftPlay:
                    return "SwiftPlay";
                case Modes.Premier:
                    return "Premier";
                case Modes.GauntletGlitched:
                    return "Gauntlet: Glitched";
                default:
                    return "";
            }
        }
    }
}