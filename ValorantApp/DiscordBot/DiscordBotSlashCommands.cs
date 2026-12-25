using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.GenericExtensions;
using ValorantApp.Valorant;
using ValorantApp.Valorant.Enums;

namespace ValorantApp.DiscordBot
{
    public class DiscordBotSlashCommands : InteractionModuleBase<IInteractionContext>
    {
        private DiscordSocketClient _client;
        private IServiceProvider _servicesProvider;
        private ILogger<ValorantApp> _logger;
        private readonly LinkCommandService _linkCommands;
        private readonly MmrCommandService _mmrCommands;
        public DiscordBotSlashCommands(DiscordSocketClient client, IServiceProvider servicesProvider, ILogger<ValorantApp> logger, LinkCommandService linkCommands, MmrCommandService mmrCommands)
        {
            _linkCommands = linkCommands;
            _mmrCommands = mmrCommands;
            _client = client;
            _servicesProvider = servicesProvider;
            _logger = logger;
        }

        #region Slash Commands

        [SlashCommand("help", "List the bot's commands")]
        public async Task Help()
        {
            // Owner-only and admin-only commands are registered but not advertised.
            var commands = SlashCommandCatalog.Build(AppConfig.Current.IsProduction)
                .Where(command => command.Name is not ("heatmap" or "deleteuser"));
            await RespondSuccessAsync(string.Join("\n", commands.Select(command => $"/{command.Name} — {command.Description}")));
        }

        [SlashCommand("mmr", "Get user's Valorant MMR")]
        public async Task SlashGetMMROfDiscordUser()
        {
            await DeferAsync(); // calls HenrikDev, can take longer than Discord's 3 second limit (#198)
            IUser user = ((ISlashCommandInteraction)Context.Interaction).Data.Options.FirstOrDefault()?.Value as IUser ?? Context.User;

            MmrCommandResult result = await _mmrCommands.GetMmr(user.Id, user.Username, Context.Channel.Id);
            if (!result.Success)
            {
                await RespondErrorAsync(result.ErrorMessage!);
                return;
            }

            MmrEmbedData data = result.Data!.Value;
            EmbedBuilder embed = new EmbedBuilder()
                .WithThumbnailUrl(data.ThumbnailUrl)
                .WithAuthor
                (new EmbedAuthorBuilder
                {
                    Name = data.AuthorName
                }
                )
                .WithTitle(data.Title)
                .WithDescription(data.Description)
                .WithFooter
                (new EmbedFooterBuilder
                {
                    Text = data.FooterText
                }
                );

            await RespondSuccessAsync(embed);
        }

        [SlashCommand("addme", "Add your Valorant account to the bot")]
        public async Task AddUser()
        {
            await DeferAsync(); // calls HenrikDev and may wait for a poll tick (#198)
            IReadOnlyCollection<IApplicationCommandInteractionDataOption> slashCommandOptions = ((ISlashCommandInteraction)Context.Interaction).Data.Options;
            string username = slashCommandOptions.FirstOrDefault()!.Value.ToString()!;
            string tagname = slashCommandOptions.ElementAtOrDefault(1)!.Value.ToString()!;

            await RespondAsync(await _linkCommands.AddUser(Context.User.Id, username, tagname, Context.Channel.Id));
        }

        [SlashCommand("addchannel", "Add this channel to shamebot's send messages for you")]
        public async Task AddChannel()
        {
            await DeferAsync();
            IUser user = Context.User;

            await RespondAsync(_linkCommands.AddChannel(user.Id, user.Username, Context.Channel.Id));
        }

        [SlashCommand("deletechannel", "Delete this channel to shamebot's send messages for you. This will delete shamebot's link to your account if this is the only channel it is linked to.")]
        public async Task DeleteChannel()
        {
            await DeferAsync();
            IUser user = Context.User;

            await RespondAsync(await _linkCommands.RemoveChannel(user.Id, user.Username, Context.Channel.Id));
        }

        [SlashCommand("deleteuser", "Delete a discord user from shamebot (Admins only)")]
        public async Task DeleteUser()
        {
            await DeferAsync();
            IUser? user = ((ISlashCommandInteraction)Context.Interaction).Data.Options.FirstOrDefault()?.Value as IUser;
            if (user == null)
            {
                await RespondErrorAsync($"Invalid Discord User");
                return;
            }

            await RespondAsync(await _linkCommands.RemoveChannel(user.Id, user.Username, Context.Channel.Id));
        }

        /// <summary>
        /// DEV ONLY. Registered in SlashCommandCatalog only outside Production (dev bot), and guarded again here.
        /// Forgets your latest stored match (SQLite) so the poller re-fetches and re-posts it.
        /// </summary>
        [SlashCommand("devdeletematch", "DEV ONLY: forget your latest stored match so it is re-posted on the next poll")]
        public async Task DevDeleteLastMatch()
        {
            if (!await DeferForDevOwnerAsync())
            {
                return;
            }

            ValorantUsers? valorantUser = ValorantUsersExtension.GetRowDiscordId(Context.User.Id);
            if (valorantUser == null)
            {
                await RespondErrorAsync("No Valorant account is linked to you. Use /addme first.");
                return;
            }

            string? matchId = DevToolsExtension.GetLatestMatchIdForUser(valorantUser.Val_puuid);
            if (matchId == null)
            {
                await RespondErrorAsync("No stored match found for your account.");
                return;
            }

            bool deleted = DevToolsExtension.DeleteMatchEverywhere(matchId);
            _logger.LogWarning($"DEV: deleted match {matchId} (found in SQLite: {deleted}) for {valorantUser.Val_username}#{valorantUser.Val_tagname}");
            await RespondSuccessAsync($"Deleted match `{matchId}`. It will be re-posted on the next poll if it is still your latest match and under 3 days old.");
        }

        [SlashCommand("devdailyreport", "DEV ONLY: run the daily report now")]
        public async Task DevDailyReport(int days = 1, bool act = false)
        {
            if (!await DeferForDevOwnerAsync())
            {
                return;
            }

            BaseValorantProgram program = _servicesProvider.GetRequiredService<BaseValorantProgram>();
            int players = await program.SendDevReport(Math.Clamp(days, 1, 365), act);
            await RespondSuccessAsync(players == 0
                ? (act ? "No stored matches in the current act (or no act covers today), so nothing to report." : "No stored matches in that window, so nothing to report. Try a larger days value.")
                : $"Report for {players} player(s) sent, or queued if the outbox is on.");
        }

        /// <summary>Defers, then refuses unless this is the dev bot and the caller owns it.</summary>
        private async Task<bool> DeferForDevOwnerAsync()
        {
            await DeferAsync(); // the owner check below is a Discord request (#198)
            if (AppConfig.Current.IsProduction)
            {
                await RespondErrorAsync("This command is only available on the dev bot.");
                return false;
            }

            // Bot application owner, so no user id is hardcoded here.
            IApplication app = await Context.Client.GetApplicationInfoAsync();
            if (Context.User.Id != app?.Owner?.Id && Context.User.Id != app?.Team?.OwnerUserId)
            {
                await RespondErrorAsync("Only the bot owner can use this command.");
                return false;
            }

            return true;
        }

        // Only competitive matches.
        [SlashCommand("heatmap", "Generate a heatmap of the selected game")]
        public async Task HeatMap()
        {
            IUser user = Context.User;
            if (user.Id != 158031143231422466)
            {
                await RespondErrorAsync($"This feature is under construction!");
                return;
            }

            if (user == null)
            {
                await RespondErrorAsync($"Invalid Discord User");
                return;
            }

            if (!GetUserAndProgram(user, out BaseValorantProgram? program, out BaseValorantUser? valorantUser) || program == null || valorantUser == null)
            {
                await RespondErrorAsync($"Could not find Valorant User for Discord User {user.Username}");
                return;
            }

            // Get the last 10 comp games in 72 hours
            DateTime nowUTC = DateTime.UtcNow;
            IEnumerable<BaseValorantMatch> valorantMatches = valorantUser.GetBaseValorantMatch(nowUTC.AddHours(-72), nowUTC, true).Take(10);

            SelectMenuBuilder selectMenu = new SelectMenuBuilder()
                .WithCustomId("match_selection")
                .WithPlaceholder("Choose a competitive match")
                .WithMinValues(1)
                .WithMaxValues(1);
            //.AddOption("Option 1", "option_1", "This is option 1")
            //.AddOption("Option 2", "option_2", "This is option 2");
            //.AddOption("Match 1", "match_id", "October 10, 2029. 10:59:00 PM");

            foreach (BaseValorantMatch valorantMatch in valorantMatches)
            {
                MatchStats stats = valorantMatch.MatchStats;
                Matches matches = valorantMatch.Matches;
                string team = stats.Team ?? "Blue";
                string rounds = team == "Blue"
                    ? $"{matches.Blue_Team_Rounds_Won ?? 0} : {matches.Red_Team_Rounds_Won ?? 0}"
                    : $"{matches.Red_Team_Rounds_Won ?? 0} : {matches.Blue_Team_Rounds_Won ?? 0}";
                selectMenu.AddOption(
                    $"{matches.Map} | {rounds}"
                    , matches.Match_Id
                    , $"K/D/A: {stats.Kills}/{stats.Deaths}/{stats.Assists} | {matches.Game_Start_Patched_UTC:dd MMM yyyy h:mm tt} UTC"
                    , Emote.Parse(AgentsExtension.AgentFromString(stats.Character).Id())
                );
            }

            ComponentBuilder builder = new ComponentBuilder()
                .WithSelectMenu(selectMenu);

            // Include maybe a summary of the past 10 matches in the embed with user info?
            await RespondAsync(components: builder.Build());
        }

        #endregion Slash Commands

        #region Component Interactions

        [ComponentInteraction("match_selection")]
        public async Task MatchSelection(string[] selectedMatches)
        {
            IUser user = Context.User;
            if (user.Id != 158031143231422466 || selectedMatches.IsNullOrEmpty())
            {
                await RespondErrorAsync($"This feature is under construction!");
                return;
            }

            IUserMessage origMessage = ((IComponentInteraction)Context.Interaction).Message;
            string selectedMatch = selectedMatches.First();

            // Select menus should time out after 5 hours.
            if (origMessage.Timestamp.UtcDateTime <= DateTime.UtcNow.AddHours(-5))
            {
                await RespondErrorAsync("Select menu has timed out, please run the original command again.");
                return;
            }

            string basePath = AppDomain.CurrentDomain.BaseDirectory;
            string imageFolderName = "Images";
            string imageFileName = "result.png";
            string imagesPath = Path.Combine(basePath, imageFolderName);
            string imagePath = Path.Combine(imagesPath, imageFileName);

            // add match id to footer.
            EmbedBuilder embed = new EmbedBuilder()
                    .WithImageUrl($"attachment://{imageFileName}")
                    .WithFooter($"Match-id {selectedMatch}");

            SelectMenuBuilder roundMenu = new SelectMenuBuilder()
                .WithCustomId("round_selection")
                .WithPlaceholder("Choose a round")
                .WithMinValues(1)
                .WithMaxValues(1)
                .AddOption("Round 1", "1", "Blue win")
                .AddOption("Round 2", "2", "Red win");

            SelectMenuBuilder killEventMenu = new SelectMenuBuilder()
                .WithCustomId("kill_event_selection")
                .WithPlaceholder("Choose an event")
                .WithMinValues(1)
                .WithMaxValues(1)
                .AddOption("Raze -> Raze", "1", "Raze name -> Raze name")
                .AddOption("Raze -> Neon", "2", "Raze name -> Neon name");

            ComponentBuilder builder = new ComponentBuilder()
                .WithSelectMenu(roundMenu, 0)
                .WithSelectMenu(killEventMenu, 1);

            await RespondWithFileAsync(filePath: imagePath, embed: embed.Build(), components: builder.Build());
        }

        [ComponentInteraction("round_selection")]
        public async Task RoundSelection(string[] selectedRounds)
        {
            IUser user = Context.User;
            if (user.Id != 158031143231422466 || selectedRounds.IsNullOrEmpty())
            {
                await RespondErrorAsync($"This feature is under construction!");
                return;
            }

            var originalMessage = ((IComponentInteraction)Context.Interaction).Message;
            string round = selectedRounds.FirstOrDefault() ?? string.Empty;

            // Select menus should time out after 5 hours.
            if (originalMessage.Timestamp.UtcDateTime <= DateTime.UtcNow.AddHours(-5))
            {
                await RespondErrorAsync("Select menu has timed out, please run the original command again.");
                return;
            }

            // update kill events based off of round and match id
            SelectMenuBuilder killEventMenu = new SelectMenuBuilder()
                .WithCustomId("kill_event_selection")
                .WithPlaceholder($"Choose an event in round {round}")
                .WithMinValues(1)
                .WithMaxValues(1)
                .AddOption("Neon -> Raze", "1", "Neon name -> Raze name")
                .AddOption("Raze -> Neon", "2", "Raze name -> Neon name");
            var temp1 = originalMessage.Components.First(x => x is ActionRowComponent actionRow && actionRow.Components.FirstOrDefault() is IInteractableComponent interactable && interactable.CustomId == "round_selection");
            List<IMessageComponent> components = new();
            components.Add(temp1);
            components.Add(killEventMenu.Build());
            ComponentBuilder builder = ComponentBuilder.FromComponents(components);

            // Edit the original message with the updated select menu
            await Context.Interaction.ModifyOriginalResponseAsync(msg => msg.Components = builder.Build());
        }

        [ComponentInteraction("kill_event_selection")]
        public async Task KillEventSelection(string[] selectedKillEvents)
        {
            IUser user = Context.User;
            if (user.Id != 158031143231422466)
            {
                await RespondErrorAsync($"This feature is under construction!");
                return;
            }

            var originalMessage = ((IComponentInteraction)Context.Interaction).Message;
            string killEvent = selectedKillEvents.FirstOrDefault() ?? string.Empty;

            // Select menus should time out after 5 hours.
            if (originalMessage.Timestamp.UtcDateTime <= DateTime.UtcNow.AddHours(-5))
            {
                await RespondErrorAsync("Select menu has timed out, please run the original command again.");
                return;
            }

            string basePath = AppDomain.CurrentDomain.BaseDirectory;
            string imageFolderName = "Images";
            string imageFileName = "result.png";
            string imagesPath = Path.Combine(basePath, imageFolderName);
            string imagePath = Path.Combine(imagesPath, imageFileName);

            var existingEmbed = originalMessage.Embeds.FirstOrDefault();
            if (existingEmbed != null)
            {
                EmbedBuilder updatedEmbed = existingEmbed.ToEmbedBuilder()
                    .WithImageUrl($"attachment://{imageFileName}");

                // Modify the original message with the updated embed
                await originalMessage.ModifyAsync(msg =>
                {
                    msg.Embed = updatedEmbed.Build();
                });
            }
        }

        #endregion Component Interactions

        #region Helpers

        private bool IsUserAndTag(string riotID, out string username, out string tagname)
        {
            username = "";
            tagname = "";
            if (riotID == null)
            {
                return false;
            }

            int splitHashTag = riotID.IndexOf("#");
            if (splitHashTag < 0)
            {
                return false;
            }

            username = riotID.Substring(0, splitHashTag);
            tagname = riotID.Substring(splitHashTag + 1);

            return true;
        }

        private bool GetUserAndProgram(IUser userInfo, out BaseValorantProgram? program, out BaseValorantUser? valorantUser)
        {
            program = null;
            valorantUser = null;

            ValorantUsers? valorantUserDB = ValorantUsersExtension.GetRowDiscordId(userInfo.Id);
            if (valorantUserDB == null)
            {
                return false;
            }

            program = _servicesProvider.GetRequiredService<BaseValorantProgram>();
            valorantUser = program.GetValorantUser(valorantUserDB.Val_puuid);
            if (valorantUser == null)
            {
                return false;
            }

            return true;
        }

        // Commands that deferred must reply with a follow-up, so every reply in this module goes through here.
        protected override Task RespondAsync(string? text = null, Embed[]? embeds = null, bool isTTS = false, bool ephemeral = false, AllowedMentions? allowedMentions = null, RequestOptions? options = null, MessageComponent? components = null, Embed? embed = null, PollProperties? poll = null, MessageFlags flags = MessageFlags.None) =>
            InteractionReplies.SendAsync(Context.Interaction, text, embed, components);

        private async Task RespondErrorAsync(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }

            EmbedBuilder embed = new EmbedBuilder()
                .WithDescription(message)
                .WithColor(Color.DarkRed);

            await RespondAsync(embed: embed.Build());
        }

        private async Task RespondSuccessAsync(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }

            EmbedBuilder embed = new EmbedBuilder()
                .WithDescription(message)
                .WithColor(Color.DarkGreen);

            await RespondAsync(embed: embed.Build());
        }

        private Task RespondAsync(CommandResult result) =>
            result.Success ? RespondSuccessAsync(result.Message) : RespondErrorAsync(result.Message);

        private async Task RespondSuccessAsync(EmbedBuilder embed)
        {
            embed.WithColor(Color.DarkGreen);

            await RespondAsync(embed: embed.Build());
        }

        #endregion Helpers

    }
}
