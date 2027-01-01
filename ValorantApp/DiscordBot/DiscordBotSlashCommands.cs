using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.Valorant;

namespace ValorantApp.DiscordBot
{
    public class DiscordBotSlashCommands : InteractionModuleBase<IInteractionContext>
    {
        private DiscordSocketClient _client;
        private IServiceProvider _servicesProvider;
        private ILogger<ValorantApp> _logger;
        private readonly LinkCommandService _linkCommands;
        private readonly MmrCommandService _mmrCommands;
        private readonly StatsCommandService _statsCommands;
        private readonly Last10CommandService _last10Commands;
        public DiscordBotSlashCommands(DiscordSocketClient client, IServiceProvider servicesProvider, ILogger<ValorantApp> logger, LinkCommandService linkCommands, MmrCommandService mmrCommands, StatsCommandService statsCommands, Last10CommandService last10Commands)
        {
            _linkCommands = linkCommands;
            _mmrCommands = mmrCommands;
            _statsCommands = statsCommands;
            _last10Commands = last10Commands;
            _client = client;
            _servicesProvider = servicesProvider;
            _logger = logger;
        }

        #region Slash Commands

        [SlashCommand("help", "List the bot's commands")]
        public async Task Help()
        {
            // Admin-only commands are registered but not advertised.
            var commands = SlashCommandCatalog.Build(AppConfig.Current.IsProduction)
                .Where(command => command.Name is not "deleteuser");
            await RespondSuccessAsync(string.Join("\n", commands.Select(command => $"/{command.Name} — {command.Description}")));
        }

        [SlashCommand("last10", "Show your recent competitive games")]
        public async Task Last10()
        {
            await DeferAsync();
            var result = _last10Commands.GetLast10(Context.User.Id);
            if (result.ErrorMessage != null)
            {
                await RespondErrorAsync(result.ErrorMessage);
                return;
            }
            await RespondSuccessAsync(new EmbedBuilder().WithTitle(result.Title).WithDescription(result.Description));
        }

        [SlashCommand("rrgraph", "Show your recent competitive RR change")]
        public async Task RrGraph()
        {
            await DeferAsync();
            CommandResult result = RrGraphCommand.Get(Context.User.Id);
            if (!result.Success)
            {
                await RespondErrorAsync(result.Message);
                return;
            }
            await RespondSuccessAsync(new EmbedBuilder().WithTitle("Competitive net RR change").WithDescription(result.Message));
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

            if (!string.IsNullOrWhiteSpace(data.PeakRank))
                embed.AddField("Peak rank", data.PeakRank);

            await RespondSuccessAsync(embed);
        }

        [SlashCommand("today", "Get your competitive stats since 11:00 UTC")]
        public async Task Today()
        {
            await DeferAsync();
            MmrCommandResult result = _mmrCommands.GetToday(Context.User.Id, Context.User.Username, Context.Channel.Id);
            if (!result.Success)
            {
                await RespondErrorAsync(result.ErrorMessage!);
                return;
            }
            MmrEmbedData data = result.Data!.Value;
            await RespondSuccessAsync(new EmbedBuilder().WithAuthor(data.AuthorName).WithTitle(data.Title).WithDescription(data.Description));
        }

        [SlashCommand("stats", "Get your competitive stats for an act")]
        public async Task Stats()
        {
            await DeferAsync();
            string? act = ((ISlashCommandInteraction)Context.Interaction).Data.Options.FirstOrDefault()?.Value as string;
            StatsCommandResult result = _statsCommands.GetStats(Context.User.Id, Context.User.Username, Context.Channel.Id, act);
            if (!result.Success)
            {
                await RespondErrorAsync(result.ErrorMessage!);
                return;
            }
            StatsEmbedData data = result.Data!.Value;
            await RespondSuccessAsync(new EmbedBuilder().WithTitle(data.Title).WithDescription(data.Description));
        }

        [SlashCommand("headshot", "Get your competitive headshot percentage")]
        public async Task SlashHeadshot(int days = 30)
        {
            await DeferAsync();
            DateTime nowUtc = (_servicesProvider.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            await RespondAsync(HeadshotCommand.Get(Context.User.Id, days, nowUtc));
        }

        [SlashCommand("playedwith", "Games played together over the last two months")]
        public async Task PlayedWith()
        {
            await DeferAsync();
            var options = ((ISlashCommandInteraction)Context.Interaction).Data.Options;
            var target = (IUser)options.First().Value;
            StatsCommandResult result = _statsCommands.GetPlayedWith((Context.User.Id, Context.User.Username), (target.Id, target.Username), Context.Channel.Id);
            if (!result.Success)
            {
                await RespondErrorAsync(result.ErrorMessage!);
                return;
            }
            StatsEmbedData data = result.Data!.Value;
            await RespondSuccessAsync(new EmbedBuilder().WithTitle(data.Title).WithDescription(data.Description));
        }

        [SlashCommand("stack", "Competitive win rate of a five-stack over the last two months")]
        public async Task Stack()
        {
            await DeferAsync();
            var options = ((ISlashCommandInteraction)Context.Interaction).Data.Options;
            var players = options.Select(option => (IUser)option.Value).Select(user => (user.Id, user.Username)).ToList();
            StatsCommandResult result = _statsCommands.GetStack(players, Context.Channel.Id);
            if (!result.Success)
            {
                await RespondErrorAsync(result.ErrorMessage!);
                return;
            }
            StatsEmbedData data = result.Data!.Value;
            await RespondSuccessAsync(new EmbedBuilder().WithTitle(data.Title).WithDescription(data.Description));
        }

        [SlashCommand("party", "Competitive win rate of a duo or trio over the last two months")]
        public async Task Party()
        {
            await DeferAsync();
            var options = ((ISlashCommandInteraction)Context.Interaction).Data.Options;
            var players = options.Select(option => (IUser)option.Value).Select(user => (user.Id, user.Username)).ToList();
            StatsCommandResult result = _statsCommands.GetParty(players, Context.Channel.Id);
            if (!result.Success)
            {
                await RespondErrorAsync(result.ErrorMessage!);
                return;
            }
            StatsEmbedData data = result.Data!.Value;
            await RespondSuccessAsync(new EmbedBuilder().WithTitle(data.Title).WithDescription(data.Description));
        }

        [SlashCommand("duos", "Compare duo competitive win rates together and apart")]
        public async Task Duos()
        {
            await DeferAsync();
            StatsCommandResult result = _statsCommands.GetDuos(Context.Channel.Id);
            if (!result.Success)
            {
                await RespondErrorAsync(result.ErrorMessage!);
                return;
            }
            StatsEmbedData data = result.Data!.Value;
            await RespondSuccessAsync(new EmbedBuilder().WithTitle(data.Title).WithDescription(data.Description));
        }

        [SlashCommand("addme", "Add your Valorant account to the bot")]
        public async Task AddUser()
        {
            await DeferAsync(); // calls HenrikDev and may wait for a poll tick (#198)
            IReadOnlyCollection<IApplicationCommandInteractionDataOption> slashCommandOptions = ((ISlashCommandInteraction)Context.Interaction).Data.Options;
            string username = slashCommandOptions.FirstOrDefault()!.Value.ToString()!;
            string tagname = slashCommandOptions.ElementAtOrDefault(1)!.Value.ToString()!;

            var daysOption = slashCommandOptions.Skip(2).FirstOrDefault(option => option.Name == "days");
            int? days = daysOption == null ? null : Convert.ToInt32(daysOption.Value);
            await RespondAsync(await _linkCommands.AddUser(Context.User.Id, username, tagname, Context.Channel.Id, days));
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

            _servicesProvider.GetRequiredService<BaseValorantProgram>().AllowDevMatchRecap(matchId);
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

        #endregion Slash Commands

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
