using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ValorantApp.Database.Extensions;
using ValorantApp.Database.Tables;
using ValorantApp.GenericExtensions;
using ValorantApp.Valorant;

namespace ValorantApp.DiscordBot
{
    /// <summary>Outcome of a command: a message to show the user and whether it was a success.</summary>
    public readonly record struct CommandResult(bool Success, string Message)
    {
        public static CommandResult Ok(string message) => new(true, message);

        public static CommandResult Error(string message) => new(false, message);
    }

    /// <summary>
    /// The logic of the account/channel linking slash commands (/addme, /addchannel, /deletechannel, /deleteuser),
    /// free of Discord.Net types so it can be tested. The slash command handlers in
    /// <see cref="DiscordBotSlashCommands"/> only translate the interaction into plain arguments and show the result.
    /// </summary>
    public class LinkCommandService
    {
        private static readonly object AddUserLock = new();
        private readonly BaseValorantProgram _program;
        private readonly IHenrikApi _henrikApi;
        private readonly IServiceProvider _servicesProvider;
        private readonly ILogger<LinkCommandService> _logger;

        public LinkCommandService(BaseValorantProgram program, IHenrikApi henrikApi, IServiceProvider servicesProvider, ILogger<LinkCommandService> logger)
        {
            _program = program;
            _henrikApi = henrikApi;
            _servicesProvider = servicesProvider;
            _logger = logger;
        }

        /// <summary>/addme: link a Riot account to the calling Discord user and subscribe the current channel.</summary>
        public async Task<CommandResult> AddUser(ulong discordUserId, string? username, string? tagname, ulong channelId, int? days = null)
        {
            if (username.IsNullOrEmpty() || tagname.IsNullOrEmpty())
            {
                return CommandResult.Error("Riot username or tagname cannot be empty");
            }

            if (days is < 1 or > 30)
            {
                return CommandResult.Error("Days must be between 1 and 30.");
            }

            await _program.ReloadFromDB();
            var accounts = ValorantUsersExtension.GetAllRows().Where(row => row.Disc_id == discordUserId).ToList();
            if (days == null && accounts.Any(row => row.Expires_at == null))
            {
                return CommandResult.Error("Shamebot only accepts one valorant account per discord user!");
            }

            BaseValorantUser? valorantUser;
            try
            {
                var lookup = await BaseValorantUser.CreateFromAccountLookupAsync(username!, tagname!, "na", discordUserId, _henrikApi, _servicesProvider.GetRequiredService<ILogger<BaseValorantProgram>>());
                if (lookup.Status != HenrikStatus.Ok)
                {
                    var status = lookup.Status;
                    _logger.LogWarning($"{nameof(AddUser)} - account lookup failed: {status}");
                    return CommandResult.Error(lookup.Status switch
                    {
                        HenrikStatus.NotFound => "Valorant user not found. Please check the name and tag.",
                        HenrikStatus.RateLimited => "API rate limited. Please try again in a minute.",
                        HenrikStatus.Timeout => "API request timed out. Please try again.",
                        _ => "API failed to respond. Please try again."
                    });
                }
                valorantUser = lookup.Data!;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                // The HTTP logger already wrote the details to the API log (#107).
                _logger.LogWarning($"{nameof(AddUser)} - account lookup failed: {e.GetType().Name}. See the API log (apilogs.txt) for details.");
                return CommandResult.Error("API or connection failed. Please try again.");
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, $"{nameof(AddUser)} - Exception: {e.Message}");
                return CommandResult.Error(e is HttpRequestException
                    ? "API or connection failed. Please try again."
                    : "Something went wrong while adding the user. Please try again.");
            }

            ValorantUsers? existing;
            DateTime? expiresAt;
            lock (AddUserLock)
            {
                _program.ReloadFromDB().GetAwaiter().GetResult();
                accounts = ValorantUsersExtension.GetAllRows().Where(row => row.Disc_id == discordUserId).ToList();
                existing = ValorantUsersExtension.GetRow(valorantUser.Puuid);
                if (existing != null && existing.Disc_id != discordUserId)
                    return CommandResult.Error("Shamebot only accepts one instance of a valorant account! Please ensure no one else is using your account.");
                if (days == null && accounts.Any(row => row.Val_puuid != valorantUser.Puuid && row.Expires_at == null))
                    return CommandResult.Error("Shamebot only accepts one valorant account per discord user!");
                if (existing != null && existing.Expires_at == null && days != null)
                    return CommandResult.Error("A permanent account cannot get an expiry.");
                if (days != null && accounts.Any(row => row.Val_puuid != valorantUser.Puuid && row.Expires_at != null && row.Is_active))
                    return CommandResult.Error("You already have an active temporary account.");

                DateTime now = _program.NowUtc;
                expiresAt = days.HasValue ? now.AddDays(days.Value) : null;
                if (existing == null)
                {
                    valorantUser.UserInfo.Expires_at = expiresAt;
                    valorantUser.PersistUser();
                }
                else
                {
                    ValorantUsersExtension.SetDuration(existing.Val_puuid, expiresAt, !existing.Is_active && existing.Expires_at != null, now);
                }
                valorantUser.AddChannelId(channelId);
            }

            // Reload the program. This will restart the queue of users.
            // Grab the reloaded user to ensure it created in the valorant program
            await _program.ReloadFromDB();
            valorantUser = _program.GetValorantUser(valorantUser.Puuid);

            if (valorantUser == null)
            {
                _logger.LogError($"{username}#{tagname} was not created after reloading the DB.");
                return CommandResult.Error("Valorant user was unable to be created after being added to the database. Error.");
            }

            string name = $"Valorant User {valorantUser.UserInfo.Val_username}#{valorantUser.UserInfo.Val_tagname}";
            if (existing != null)
                return CommandResult.Ok(expiresAt.HasValue
                    ? $"{name} updated! Expires <t:{new DateTimeOffset(expiresAt.Value).ToUnixTimeSeconds()}:f>."
                    : $"{name} updated! It is now permanent.");
            return CommandResult.Ok(expiresAt.HasValue
                ? $"{name} created! Expires <t:{new DateTimeOffset(expiresAt.Value).ToUnixTimeSeconds()}:f>."
                : $"{name} created!");
        }

        /// <summary>/addchannel: also post this user's updates to the current channel.</summary>
        public CommandResult AddChannel(ulong discordUserId, string discordUsername, ulong channelId)
        {
            var accounts = ValorantUsersExtension.GetAllRows()
                .Where(row => row.Disc_id == discordUserId && (row.Expires_at == null || row.Is_active))
                .ToList();
            if (accounts.Count == 0)
                return CommandResult.Error($"Could not find Valorant User for Discord User {discordUsername}");

            bool changed = false;
            foreach (var account in accounts)
            {
                var user = _program.GetValorantUser(account.Val_puuid);
                if (user != null && user.AddChannelId(channelId)) changed = true;
            }
            return changed
                ? CommandResult.Ok($"Channel is added for Discord User {discordUsername}")
                : CommandResult.Error($"Channel is already present or could not be added for Discord User {discordUsername}");
        }

        /// <summary>
        /// /deletechannel and /deleteuser: stop posting this user's updates to the current channel, and unlink the
        /// account entirely if that was its only channel.
        /// </summary>
        public async Task<CommandResult> RemoveChannel(ulong discordUserId, string discordUsername, ulong channelId)
        {
            var accounts = ValorantUsersExtension.GetAllRows().Where(row => row.Disc_id == discordUserId).ToList();
            if (accounts.Count == 0)
                return CommandResult.Error($"Could not find Valorant User for Discord User {discordUsername}");

            bool changed = false;
            foreach (var account in accounts)
            {
                bool expired = account.Expires_at != null && !account.Is_active;
                BaseValorantUser? user = expired ? null : _program.GetValorantUser(account.Val_puuid);
                bool removed = expired
                    ? ValorantChannelMappingsExtension.RemoveRow(new ValorantChannelMappings(account.Val_puuid, channelId))
                    : user != null && user.RemoveChannelId(channelId);
                if (!removed) continue;
                changed = true;
                if (!ValorantChannelMappingsExtension.GetRowDiscordId(account.Val_puuid).Any())
                {
                    if (expired) ValorantUsersExtension.DeleteRow(account.Val_puuid, discordUserId);
                    else await _program.DeleteUser(account.Val_puuid);
                }
            }
            if (!changed)
                return CommandResult.Error($"Channel is not present or could not be removed for Discord User {discordUsername}");
            bool hasAccounts = ValorantUsersExtension.GetAllRows().Any(row => row.Disc_id == discordUserId);
            return CommandResult.Ok(hasAccounts
                ? $"Channel is deleted for Discord User {discordUsername}"
                : $"Discord User {discordUsername} is no longer associated to Shamebot.");
        }
    }
}
