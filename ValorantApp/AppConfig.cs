using Microsoft.Extensions.Configuration;

namespace ValorantApp
{
    /// <summary>
    /// Secrets and the dev/prod switch. Layers, later wins: dotnet user-secrets (Development only), then environment
    /// variables with the VALORANTAPP_ prefix (VALORANTAPP_Discord__BotToken is the key Discord:BotToken). Prod gets its
    /// variables from the systemd EnvironmentFile. Built once in Main, read through <see cref="Current"/> (the DAOs are
    /// static, so no DI). See docs/plans/secrets-and-config.md.
    /// </summary>
    public sealed class AppConfig
    {
        public const string EnvVar = "VALORANTAPP_ENV";
        public const string Prefix = "VALORANTAPP_";
        public const string DefaultSqlite = "Data Source=myDatabase.db;";

        public const string BotTokenKey = "Discord:BotToken";
        public const string HenrikKeyKey = "Henrik:ApiKey";
        public const string SqliteKey = "ConnectionStrings:Sqlite";
        public const string MetricsPortKey = "Metrics:Port";
        public const string OutboxEnabledKey = "Outbox:Enabled";
        public const string HealthPortKey = "Health:Port";

        /// <summary>Until <see cref="Load"/> runs (tests that skip Main): production-like, so nothing dev-only is enabled, and no secrets.</summary>
        public static AppConfig Current { get; private set; } = new() { IsProduction = true };

        public bool IsProduction { get; init; }

        public string? BotToken { get; init; }

        public string? HenrikApiKey { get; init; }

        public string Sqlite { get; init; } = DefaultSqlite;

        /// <summary>Port for the Prometheus /metrics endpoint. Null (unset, not a number or outside 1-65535) is off.</summary>
        public int? MetricsPort { get; init; }

        /// <summary>When true (the default when the key is absent, #300, except in test mode: replay and the out-of-process E2E tests exit before the dispatcher sends, so they keep posting directly), poll recaps and rank changes are queued in the SQLite outbox and sent by the dispatcher. Outbox:Enabled=false posts directly. An unparsable value is false.</summary>
        public bool OutboxEnabled { get; init; }

        /// <summary>Port for the /healthz liveness endpoint (#257). Null (unset or invalid) is off.</summary>
        public int? HealthPort { get; init; }

        /// <summary>VALORANTAPP_ENV: unset or empty is Development, so prod has to opt in. Anything else but Development/Production throws.</summary>
        public static bool IsProductionEnv(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Trim().Equals("Development", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (value.Trim().Equals("Production", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            throw new InvalidOperationException($"{EnvVar} has invalid value '{value}'. Expected Development or Production.");
        }

        /// <summary>Builds the config from user-secrets and the environment and makes it <see cref="Current"/>. Throws if a required key is missing.</summary>
        public static AppConfig Load(AppOptions options)
        {
            bool production = IsProductionEnv(Environment.GetEnvironmentVariable(EnvVar));
            ConfigurationBuilder builder = new();
            if (!options.TestMode)
            {
                // Test mode never reads secrets (it needs none), so a malformed secrets file can't break replay or E2E runs.
                if (!production)
                {
                    builder.AddUserSecrets(typeof(AppConfig).Assembly, optional: true);
                }

                builder.AddEnvironmentVariables(Prefix);
            }

            return Current = From(builder.Build(), production, options.TestMode);
        }

        /// <summary>Test mode needs no secrets (it never logs into Discord or calls HenrikDev). Otherwise missing or blank keys throw, naming the keys and never values.</summary>
        public static AppConfig From(IConfiguration config, bool production, bool testMode)
        {
            // Trimmed: a CRLF env file sourced by the nohup fallback would otherwise leave a \r in the token.
            string? Get(string key) => string.IsNullOrWhiteSpace(config[key]) ? null : config[key]!.Trim();

            AppConfig result = new()
            {
                IsProduction = production,
                BotToken = Get(BotTokenKey),
                HenrikApiKey = Get(HenrikKeyKey),
                Sqlite = Get(SqliteKey) ?? DefaultSqlite,
                MetricsPort = int.TryParse(Get(MetricsPortKey), out int port) && port is > 0 and <= 65535 ? port : null,
                OutboxEnabled = Get(OutboxEnabledKey) is null ? !testMode : (bool.TryParse(Get(OutboxEnabledKey), out bool outboxEnabled) && outboxEnabled),
                HealthPort = int.TryParse(Get(HealthPortKey), out int healthPort) && healthPort is > 0 and <= 65535 ? healthPort : null,
            };

            if (!testMode)
            {
                string[] missing = new[] { (BotTokenKey, result.BotToken), (HenrikKeyKey, result.HenrikApiKey) }
                    .Where(k => k.Item2 == null).Select(k => k.Item1).ToArray();
                if (missing.Length > 0)
                {
                    throw new InvalidOperationException(
                        $"Missing required configuration: {string.Join(", ", missing)}. Refusing to start. Environment is {(production ? "Production" : "Development")}; " +
                        $"set them as {Prefix}<key with : written as __> (Production) or with dotnet user-secrets (Development).");
                }
            }

            return result;
        }
    }
}
