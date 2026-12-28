using Discord;

namespace ValorantApp.DiscordBot
{
    public static class SlashCommandCatalog
    {
        public static List<SlashCommandBuilder> Build(bool isProduction)
        {
            List<SlashCommandBuilder> globalCommandList = new()
            {
                new SlashCommandBuilder()
                    .WithName("help")
                    .WithDescription("List the bot's commands")
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("last10")
                    .WithDescription("Show your recent competitive games")
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("rrgraph")
                    .WithDescription("Show your recent competitive RR change")
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("mmr")
                    .WithDescription("Get user's Valorant MMR")
                    .AddOption("username", ApplicationCommandOptionType.User, "The username of the user to get MMR for", isRequired: false)
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("today")
                    .WithDescription("Get your competitive stats since 11:00 UTC")
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("stats")
                    .WithDescription("Get your competitive stats for an act")
                    .AddOption("act", ApplicationCommandOptionType.String, "Act, for example E26A6 (default: current act)", isRequired: false)
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("headshot")
                    .WithDescription("Get your competitive headshot percentage")
                    .AddOption("days", ApplicationCommandOptionType.Integer, "How many days back (default 30)", isRequired: false)
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("playedwith")
                    .WithDescription("Games played together over the last two months")
                    .AddOption("player", ApplicationCommandOptionType.User, "Player to compare with", isRequired: true)
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("stack")
                    .WithDescription("Competitive win rate of a five-stack over the last two months")
                    .AddOption("player1", ApplicationCommandOptionType.User, "Player 1", isRequired: true)
                    .AddOption("player2", ApplicationCommandOptionType.User, "Player 2", isRequired: true)
                    .AddOption("player3", ApplicationCommandOptionType.User, "Player 3", isRequired: true)
                    .AddOption("player4", ApplicationCommandOptionType.User, "Player 4", isRequired: true)
                    .AddOption("player5", ApplicationCommandOptionType.User, "Player 5", isRequired: true)
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("party")
                    .WithDescription("Competitive win rate of a duo or trio over the last two months")
                    .AddOption("player1", ApplicationCommandOptionType.User, "Player 1", isRequired: true)
                    .AddOption("player2", ApplicationCommandOptionType.User, "Player 2", isRequired: true)
                    .AddOption("player3", ApplicationCommandOptionType.User, "Player 3", isRequired: false)
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("duos")
                    .WithDescription("Compare duo competitive win rates together and apart")
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("addme")
                    .WithDescription("Add your Valorant account to the bot")
                    .AddOption("username", ApplicationCommandOptionType.String, "Your Valorant Riot ID", isRequired: true)
                    .AddOption("tagname", ApplicationCommandOptionType.String, "Your Valorant Riot tag", isRequired: true)
                    .AddOption(new SlashCommandOptionBuilder().WithName("days").WithType(ApplicationCommandOptionType.Integer)
                        .WithDescription("Track temporarily for 1 to 30 days").WithRequired(false).WithMinValue(1).WithMaxValue(30))
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("addchannel")
                    .WithDescription("Add this channel to shamebot's send messages for you")
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("deletechannel")
                    .WithDescription("Delete this channel for your account in shamebot, and your account if channels is empty.")
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("deleteuser")
                    .WithDescription("Delete a discord user from shamebot (Admins only)")
                    .AddOption("username", ApplicationCommandOptionType.User, "The username of the user to delete", isRequired: true)
                    .WithDefaultMemberPermissions(GuildPermission.KickMembers)
                    .WithContextTypes(InteractionContextType.Guild),
            };

            // Dev-only commands: only registered outside Production (dev bot token). Because registration is a
            // bulk overwrite, a prod start removes them from the prod bot.
            if (!isProduction)
            {
                globalCommandList.Add(new SlashCommandBuilder()
                    .WithName("devdeletematch")
                    .WithDescription("DEV ONLY: forget your latest stored match so it is re-posted on the next poll")
                    .WithContextTypes(InteractionContextType.Guild));
                globalCommandList.Add(new SlashCommandBuilder()
                    .WithName("devdailyreport")
                    .WithDescription("DEV ONLY: run the daily report now")
                    .AddOption("days", ApplicationCommandOptionType.Integer, "How many days back (default 1)", isRequired: false)
                    .AddOption("act", ApplicationCommandOptionType.Boolean, "Run the act-end report for the current act (ignores days)", isRequired: false)
                    .WithContextTypes(InteractionContextType.Guild));
            }

            return globalCommandList;
        }
    }
}
