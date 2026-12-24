using Discord;
using Discord.Interactions;
using Discord.Net;
using Discord.WebSocket;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Prometheus;
using Serilog;
using Serilog.Extensions.Logging;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using ValorantApp.Database.Extensions;
using ValorantApp.DiscordBot;
using ValorantApp.GenericUtils;
using ValorantApp.Valorant;

namespace ValorantApp
{
    public class ValorantApp
    {
        private DiscordSocketClient _client;
        private InteractionService _interactions;
        private IServiceProvider _servicesProvider;
        private readonly BaseValorantProgram _program;
        private readonly ILogger<ValorantApp> _logger;
        private readonly Counter<long> _commandCount;
        private readonly Histogram<double> _interactionDelay;

        static void Main(string[] args)
        {
            LogUnhandledExceptions();
            bool dailyReportJob = args is ["daily-report"];
            ConfigureLogging(toFiles: !dailyReportJob);

            AppOptions options = AppOptions.FromEnvironment();

            if (options.TestMode)
            {
                // Fail closed: never the configured database.
                DbSettings.Sqlite = $"Data Source={options.SqlitePath}";
            }

            // Fail fast on missing secrets, before the database is touched. Logs key names only.
            AppConfig.Load(options);

            if (dailyReportJob)
            {
                Environment.ExitCode = RunDailyReportJob(options);
                Log.CloseAndFlush();
                return;
            }

            // A bot that can't open its database would still log in and look healthy while tracking nobody (#226): exit instead.
            if (!ITable.CreateTables(DbSettings.Sqlite))
            {
                throw new InvalidOperationException("Could not open or create the SQLite database. Refusing to start; see the earlier error for the cause.");
            }

            ServiceProvider serviceProvider = BuildServices(options);
            if (options.TestMode)
            {
                RunTestMode(serviceProvider, options);
                return;
            }

            ValorantApp program = serviceProvider.GetRequiredService<ValorantApp>();
            StartMetricsServer(AppConfig.Current.MetricsPort, serviceProvider.GetRequiredService<BaseValorantProgram>(), serviceProvider.GetRequiredService<ILogger<ValorantApp>>());
            StartHealthServer(AppConfig.Current.HealthPort, serviceProvider.GetRequiredService<BaseValorantProgram>(), serviceProvider.GetRequiredService<ILogger<ValorantApp>>());

            // docker stop and Ctrl+C: finish running work instead of dying in the middle of it.
            using CancellationTokenSource shutdown = new();
            void OnSignal(PosixSignalContext context)
            {
                context.Cancel = true;
                shutdown.Cancel();
            }
            using PosixSignalRegistration sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
            using PosixSignalRegistration sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);

            program.RunBotAsync(shutdown.Token).GetAwaiter().GetResult();
            Log.CloseAndFlush();
        }

        /// <summary>Runs the daily report once and exits: no Discord login, timers, metrics or health server (#274).</summary>
        private static int RunDailyReportJob(AppOptions options)
        {
            // CreateTables or the first query would create an empty database at a wrong path and report nothing.
            if (!DatabaseExists(DbSettings.Sqlite))
            {
                throw new InvalidOperationException("The SQLite database does not exist. Refusing to run the daily report job.");
            }

            if (!ITable.CreateTables(DbSettings.Sqlite))
            {
                throw new InvalidOperationException("Could not open or create the SQLite database tables. Refusing to run the daily report job; see the earlier error for the cause.");
            }

            using ServiceProvider serviceProvider = BuildServices(options);
            return serviceProvider.GetRequiredService<BaseValorantProgram>().RunDailyReportJobAsync().GetAwaiter().GetResult();
        }

        internal static bool DatabaseExists(string connectionString) =>
            File.Exists(new SqliteConnectionStringBuilder(connectionString).DataSource);

        private static int _meterAdapterConfigured;
        private static readonly double[] RecapDelayBuckets = [5, 10, 15, 30, 45, 60, 90, 120, 180, 300, 600, 900, 1800, 3600];

        internal static void ConfigureMeterAdapter()
        {
            if (Interlocked.Exchange(ref _meterAdapterConfigured, 1) != 0)
            {
                return;
            }

            Metrics.ConfigureMeterAdapter(options =>
            {
                // Keep low-volume bounded counters alive as long as prometheus-net allows (max 1 day) so increase() doesn't drop the first event.
                options.MetricsExpireAfter = TimeSpan.FromDays(1);
                Func<Instrument, double[]> defaultBuckets = options.ResolveHistogramBuckets;
                options.ResolveHistogramBuckets = instrument =>
                    instrument.Name == "match.recap.delay" ? RecapDelayBuckets : defaultBuckets(instrument);
            });
        }

        internal static void InitializeMetrics(BaseValorantProgram program)
        {
            ConfigureMeterAdapter();
            // prometheus-net starts its MeterListener on the first DefaultRegistry collect, so collect once before seeding.
            Metrics.DefaultRegistry.CollectAndExportAsTextAsync(Stream.Null).GetAwaiter().GetResult();
            program.TouchCounters();
        }

        private static void StartMetricsServer(int? port, BaseValorantProgram program, ILogger<ValorantApp> logger)
        {
            if (port == null)
            {
                return;
            }

            try
            {
                InitializeMetrics(program);
                new MetricServer(port.Value).Start();
            }
            catch (Exception ex)
            {
                // Telemetry must never stop the bot.
                logger.LogError(ex, $"Metrics server failed to start on port {port}.");
            }
        }

        private static void StartHealthServer(int? port, BaseValorantProgram program, ILogger<ValorantApp> logger)
        {
            if (port == null)
            {
                return;
            }

            try
            {
                new GenericUtils.HealthServer(port.Value, () => program.IsPollHealthy()).Start();
            }
            catch (Exception ex)
            {
                // The probe must never stop the bot.
                logger.LogError(ex, $"Health server failed to start on port {port}.");
            }
        }

        private static void LogUnhandledExceptions()
        {
            // Created per event: this is registered before ConfigureLogging, and a logger keeps the config it was made with.
            static ILogger<ValorantApp> Logger() => new SerilogLoggerFactory().CreateLogger<ValorantApp>();

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                ILogger<ValorantApp> logger = Logger();
                logger.LogCritical(e.ExceptionObject as Exception, "Unhandled exception, the process is exiting.");
                Console.Error.WriteLine("Unhandled exception. " + e.ExceptionObject);
                Log.CloseAndFlush();
                // As PID 1 (no init) the runtime's abort() is ignored and the process spins instead of exiting (#394).
                Environment.Exit(1);
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                ILogger<ValorantApp> logger = Logger();
                logger.LogError(e.Exception, "Unobserved task exception.");
            };
        }

        private static void ConfigureLogging(bool toFiles)
        {
            LoggerConfiguration config = new LoggerConfiguration()
                // For docker logs and the journal. API logs stay in their file only.
                .WriteTo.Conditional(x => !x.Properties.ContainsKey("ApiLog"), y => y.Console());
            // The daily report job runs beside the bot in the same data folder: two processes must not write one log file.
            if (toFiles)
            {
                config
                .WriteTo.Conditional(
                    x => !x.Properties.ContainsKey("ApiLog"),
                    y => y.File(
                        "logs.txt",
                        rollOnFileSizeLimit: true,
                        fileSizeLimitBytes: 10485760, // 10 MB
                        retainedFileCountLimit: 5
                    )
                )
                .WriteTo.Conditional(
                    x => x.Properties.ContainsKey("ApiLog"),
                    y => y.File(
                        "apilogs.txt",
                        rollOnFileSizeLimit: true,
                        fileSizeLimitBytes: 10485760, // 10 MB
                        retainedFileCountLimit: 10 // about 18 days, to investigate stalls
                    )
                );
            }

            Log.Logger = config.CreateLogger();
        }

        internal const int HenrikRateLimitPerMinute = 80;

        /// <summary>
        /// Builds the service container. Creating it has no side effects on Discord (the client is constructed but
        /// never connected until <see cref="RunBotAsync"/>), so tests can call it too.
        /// </summary>
        internal static ServiceProvider BuildServices(AppOptions options)
        {
            DiscordSocketConfig discordSocketConfig = new DiscordSocketConfig()
            {
                // Other config options can be presented here.
                GatewayIntents = GatewayIntents.All,
                // Unused-intent warnings repeat on every reconnect and bury real ones.
                LogGatewayIntentWarnings = false
            };

            //DiscordRestConfig discordRestConfig = new DiscordRestConfig()
            //{
            //    // Other config options can be presented here.
            //    GatewayIntents = GatewayIntents.All
            //};

            ServiceCollection services = new ServiceCollection();
            services.AddSingleton(new HenrikRateLimiter(TimeProvider.System, options.TestMode ? int.MaxValue : HenrikRateLimitPerMinute));
            services.AddHttpClient<IHenrikApi, HenrikApi>("HenrikApiClient", client =>
            {
                client.BaseAddress = new Uri(options.HenrikBaseUrl);
                // Test mode never reads real credentials.
                string? apiKey = options.TestMode ? "test-mode-token" : AppConfig.Current.HenrikApiKey;
                if (apiKey != null)
                {
                    client.DefaultRequestHeaders.Add("Authorization", apiKey);
                }
                client.Timeout = TimeSpan.FromSeconds(100);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            })
            .AddHttpMessageHandler(sp => new HenrikRateLimitHandler(sp.GetRequiredService<HenrikRateLimiter>()));
            services.AddLogging(loggingBuilder => loggingBuilder.AddSerilog(dispose: true));
            services.UseMinimalHttpLogger();
            services.AddSingleton<TimeProvider>(options.TestMode && options.FixedNow.HasValue ? new FixedTimeProvider(options.FixedNow.Value) : TimeProvider.System);
            if (options.TestMode)
            {
                services.AddSingleton<IDiscordNotifier>(new JsonLinesNotifier(options.RecordPath!));
            }
            else
            {
                services.AddSingleton<IDiscordNotifier, DiscordNotifier>();
            }
            services.AddSingleton<BaseValorantProgram>();
            services.AddSingleton(new DiscordSocketClient(discordSocketConfig));
            //services.AddSingleton(new DiscordRestClient(discordRestConfig));
            services.AddSingleton(x => new InteractionService(x.GetRequiredService<DiscordSocketClient>()));
            //services.AddSingleton<InteractionHandler>();
            services.AddSingleton<ValorantApp>();
            services.AddSingleton<LinkCommandService>();
            services.AddSingleton<MmrCommandService>();
            services.AddSingleton<DiscordBotSlashCommands>();

            //services.AddLogging()

            return services.BuildServiceProvider();
        }

        /// <summary>
        /// Test mode: run the real polling engine with the fakes from <see cref="BuildServices"/>, without ever
        /// logging into Discord. Prints READY once the timers are running, then blocks until stdin is closed.
        /// </summary>
        private static void RunTestMode(ServiceProvider serviceProvider, AppOptions options)
        {
            BaseValorantProgram program = serviceProvider.GetRequiredService<BaseValorantProgram>();
            if (!options.Manual)
            {
                program.Start(options.PollInitialDelay, options.PollInterval);
            }

            Console.WriteLine("READY");

            // Manual mode (replays): each command runs to completion before the answer line, so a driver can sequence work.
            string? line;
            while ((line = Console.In.ReadLine()) != null)
            {
                string command = line.Trim().ToLowerInvariant();
                if (!options.Manual || command.Length == 0)
                {
                    continue;
                }

                try
                {
                    switch (command)
                    {
                        case "poll":
                            program.RunPollTickAsync().GetAwaiter().GetResult();
                            break;
                        case "daily":
                            program.RunDailyCheckAsync().GetAwaiter().GetResult();
                            break;
                        case "quit":
                            Console.WriteLine("OK quit");
                            return;
                        default:
                            Console.WriteLine($"ERR unknown command '{command}'");
                            continue;
                    }

                    Console.WriteLine($"OK {command}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"ERR {command}: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        /// <summary>Test mode only: a clock frozen at <see cref="AppOptions.FixedNow"/>.</summary>
        private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;
        }

        public ValorantApp(BaseValorantProgram program, DiscordSocketClient client, InteractionService interaction, IServiceProvider servicesProvider, ILogger<ValorantApp> logger)
        {
            _program = program;
            _servicesProvider = servicesProvider;
            _interactions = interaction;
            _client = client;
            _logger = logger;

            // #235. Labels are command names (a handful) and a fixed outcome; never user or channel IDs.
            _program.Meter.CreateObservableGauge("discord.gateway.connected", () => _client.ConnectionState == ConnectionState.Connected ? 1 : 0);
            _commandCount = _program.Meter.CreateCounter<long>("discord.commands");
            _interactionDelay = _program.Meter.CreateHistogram<double>("discord.interaction.handler.delay", "s");

            string version = typeof(ValorantApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
            string commit = ExtractCommit(version);
            _program.Meter.CreateObservableGauge("build.info", () => new Measurement<int>(1, new KeyValuePair<string, object?>("commit", commit)));
            _program.SetCounterTouchCallback(TouchCommandCounters);

            _logger.LogInformation("Starting ValorantApp");
            _logger.LogInformation($"ValorantApp version {version}, {(AppConfig.Current.IsProduction ? "prod" : "dev")} on {Environment.MachineName}, pid {Environment.ProcessId}");
        }

        private void TouchCommandCounters()
        {
            foreach (string command in new[] { "mmr", "addme", "addchannel", "deletechannel", "deleteuser", "heatmap" })
            {
                _commandCount.Add(0, new KeyValuePair<string, object?>("command", command), new KeyValuePair<string, object?>("outcome", "ok"));
                _commandCount.Add(0, new KeyValuePair<string, object?>("command", command), new KeyValuePair<string, object?>("outcome", "error"));
            }
        }

        internal static string ExtractCommit(string informationalVersion)
        {
            int plus = informationalVersion.IndexOf('+');
            if (plus < 0 || plus + 1 >= informationalVersion.Length)
            {
                return "unknown";
            }

            string rev = informationalVersion[(plus + 1)..];
            int dot = rev.IndexOf('.');
            if (dot > 0)
            {
                rev = rev[..dot];
            }

            return rev.Length > 7 && !string.Equals(rev, "unknown", StringComparison.OrdinalIgnoreCase)
                ? rev[..7]
                : rev;
        }

        // Docker kills the container 10 s after SIGTERM.
        private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(8);

        public async Task RunBotAsync(CancellationToken shutdown)
        {
            string? token = AppConfig.Current.BotToken;

            // Timers used to start in BaseValorantProgram's constructor; start them here, at the same point in startup.
            _program.Start();

            _client.Log += LogAsync;

            await RegisterCommandsAsync();

            try
            {
                await _client.LoginAsync(TokenType.Bot, token).WaitAsync(shutdown);
                await _client.StartAsync().WaitAsync(shutdown);

                _client.Ready += ReadyAsync;

                // Block the program until it is closed
                await Task.Delay(Timeout.Infinite, shutdown);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                // Shutting down, possibly during a slow login.
            }

            // Discord stays connected until here, so a running tick can still post.
            await _program.StopAsync(ShutdownTimeout);
        }

        private Task LogAsync(LogMessage log)
        {
            // Discord asks the bot to reconnect many times a day; that isn't a problem to report.
            bool routineReconnect = log.Exception is GatewayReconnectException or WebSocketClosedException;
            switch (routineReconnect ? LogSeverity.Info : log.Severity)
            {
                case LogSeverity.Critical:
                    _logger.LogCritical($"Discord LogAsync {log}");
                    break;
                case LogSeverity.Error:
                    _logger.LogError($"Discord LogAsync {log}");
                    break;
                case LogSeverity.Warning:
                    _logger.LogWarning($"Discord LogAsync {log}");
                    break;
                case LogSeverity.Info:
                    _logger.LogInformation($"Discord LogAsync {log}");
                    break;
                case LogSeverity.Verbose:
                case LogSeverity.Debug:
                default:
                    _logger.LogDebug($"Discord LogAsync {log}");
                    break;
            }
            return Task.CompletedTask;
        }

        private async Task ReadyAsync()
        {
            _logger.LogInformation($"{_client.CurrentUser.Username} is connected!");

            // Let's do our global command
            List<SlashCommandBuilder> globalCommandList = new()
            {
                new SlashCommandBuilder()
                    .WithName("mmr")
                    .WithDescription("Get user's Valorant MMR")
                    .AddOption("username", ApplicationCommandOptionType.User, "The username of the user to get MMR for", isRequired: false)
                    .WithContextTypes(InteractionContextType.Guild),
                new SlashCommandBuilder()
                    .WithName("addme")
                    .WithDescription("Add your Valorant account to the bot")
                    .AddOption("username", ApplicationCommandOptionType.String, "Your Valorant Riot ID", isRequired: true)
                    .AddOption("tagname", ApplicationCommandOptionType.String, "Your Valorant Riot tag", isRequired: true)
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
                new SlashCommandBuilder()
                    .WithName("heatmap")
                    .WithDescription("Generate a heatmap of the selected game")
                    .WithContextTypes(InteractionContextType.Guild),

            };

            // Dev-only commands: only registered outside Production (dev bot token). Because registration is a
            // bulk overwrite, a prod start removes them from the prod bot.
            if (!AppConfig.Current.IsProduction)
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

            //var commands = await _client.GetGlobalApplicationCommandsAsync();
            //List<SlashCommandBuilder> newGlobalCommands = new();
            //foreach (SlashCommandBuilder scb in globalCommandList)
            //{
            //    _logger.LogInformation($"Checking command {scb.Name}");
            //    if (commands.Any(cmd => cmd.Name == scb.Name))
            //    {
            //        _logger.LogInformation($"Adding command {scb.Name}");
            //        newGlobalCommands.Add(scb);
            //    }
            //}


            try
            {
                // With global commands we don't need the guild.
                var registeredCommands = await _client.BulkOverwriteGlobalApplicationCommandsAsync(globalCommandList.Select(gcmd => gcmd.Build() as ApplicationCommandProperties).ToArray());
                _logger.LogInformation($"Registered global commands: {string.Join(", ", registeredCommands.Select(c => c.Name))}");
                // Using the ready event is a simple implementation for the sake of the example. Suitable for testing and development.
                // For a production bot, it is recommended to only run the CreateGlobalApplicationCommandAsync() once for each command.
            }
            catch (HttpException exception)
            {
                // If our command was invalid, we should catch an ApplicationCommandException. This exception contains the path of the error as well as the error message.
                // You can serialize the Error field in the exception to get a visual of where your error is.
                string json = JsonConvert.SerializeObject(exception.Errors, Formatting.Indented);

                // You can send this error somewhere or just print it to the console, for this example we're just going to print it.
                _logger.LogError(exception, $"Registering global commands failed: {json}");
            }
            //return Task.CompletedTask;

            await _program.UpdateDiscordBotConfig();
        }

        public async Task RegisterCommandsAsync()
        {
            _client.SlashCommandExecuted += HandleInteractionAsync;
            _client.SelectMenuExecuted += HandleInteractionAsync;

            // Commands run in the background, so their errors only arrive through these two events.
            _interactions.Log += LogAsync;
            _interactions.InteractionExecuted += LogFailedCommand;

            await _interactions.AddModulesAsync(Assembly.GetEntryAssembly(), _servicesProvider);
        }

        private async Task LogFailedCommand(ICommandInfo command, IInteractionContext context, Discord.Interactions.IResult result)
        {
            // Age since Discord created the interaction: the 3 second limit is measured from there (#198).
            double ageMs = (DateTimeOffset.UtcNow - context.Interaction.CreatedAt).TotalMilliseconds;
            _commandCount.Add(1, new KeyValuePair<string, object?>("command", command?.Name ?? "unknown"), new KeyValuePair<string, object?>("outcome", result.IsSuccess ? "ok" : "error"));
            string summary = $"Command {command?.Name ?? "unknown"} by user {context.User.Id} in channel {context.Channel?.Id}, finished {ageMs:0}ms after Discord sent it, responded={context.Interaction.HasResponded}";
            if (result.IsSuccess)
            {
                _logger.LogInformation(summary);
                return;
            }

            _logger.LogWarning($"{summary}, failed: {result.Error} {result.ErrorReason}");
            try
            {
                await InteractionReplies.SendFailureAsync(context.Interaction);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, $"Command {command?.Name ?? "unknown"}: could not tell the user it failed");
            }
        }

        private async Task HandleInteractionAsync(SocketInteraction arg)
        {
            try
            {
                // The 3 second reply deadline runs from when Discord created the interaction (#198).
                _interactionDelay.Record((DateTimeOffset.UtcNow - arg.CreatedAt).TotalSeconds);
                SocketInteractionContext interactionContext = new SocketInteractionContext(_client, arg);
                _logger.LogInformation($"{nameof(HandleInteractionAsync)}: interaction {arg.Id} reached the handler {(DateTimeOffset.UtcNow - arg.CreatedAt).TotalMilliseconds:0}ms after Discord sent it");
                await _interactions.ExecuteCommandAsync(interactionContext, _servicesProvider);
            }
            catch (Exception ex)
            {
                _commandCount.Add(1, new KeyValuePair<string, object?>("command", "unknown"), new KeyValuePair<string, object?>("outcome", "exception"));
                _logger.LogError(ex, $"{nameof(HandleInteractionAsync)} exception: {ex.Message}");
                try
                {
                    await InteractionReplies.SendFailureAsync(arg);
                }
                catch (Exception respondEx)
                {
                    _logger.LogWarning(respondEx, $"{nameof(HandleInteractionAsync)} failed to send error response");
                }
            }
        }

        //private async Task SelectMenuHandlerAsync(SocketMessageComponent arg)
        //{
        //    try
        //    {
        //        SocketInteractionContext interactionContext = new SocketInteractionContext(_client, arg);
        //        await _interactions.inter(interactionContext, _servicesProvider);
        //    }
        //    catch (Exception ex)
        //    {
        //        await arg.RespondAsync($"Error when executing command {arg.Data}");
        //        _logger.LogError($"{nameof(HandleInteractionAsync)} exception: {ex}");
        //    }
        //}
    }
}