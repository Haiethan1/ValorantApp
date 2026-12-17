using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using ValorantApp;

namespace ValorantAppTests
{
    /// <summary>Secrets and environment selection (issue #141). Only fake values; the one env var test cleans up after itself.</summary>
    [TestClass]
    public class AppConfigTests
    {
        private static IConfiguration Config(params (string Key, string? Value)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

        [DataTestMethod]
        [DataRow(null, false)]
        [DataRow("", false)]
        [DataRow("  ", false)]
        [DataRow("Development", false)]
        [DataRow("development", false)]
        [DataRow("Production", true)]
        [DataRow("production", true)]
        public void Environment_DefaultsToDevelopment(string? value, bool expectedProduction)
        {
            Assert.AreEqual(expectedProduction, AppConfig.IsProductionEnv(value));
        }

        [DataTestMethod]
        [DataRow("8080", 8080)]
        [DataRow("0", null)]
        [DataRow("abc", null)]
        public void HealthPort_OnlyValidPortsEnableTheEndpoint(string value, int? expected)
        {
            AppConfig config = AppConfig.From(Config((AppConfig.BotTokenKey, "a"), (AppConfig.HenrikKeyKey, "b"), (AppConfig.HealthPortKey, value)), production: false, testMode: false);
            Assert.AreEqual(expected, config.HealthPort);
        }

        [DataTestMethod]
        [DataRow("9464", 9464)]
        [DataRow("0", null)]
        [DataRow("70000", null)]
        [DataRow("abc", null)]
        public void MetricsPort_OnlyValidPortsEnableTheEndpoint(string value, int? expected)
        {
            AppConfig config = AppConfig.From(Config((AppConfig.BotTokenKey, "a"), (AppConfig.HenrikKeyKey, "b"), (AppConfig.MetricsPortKey, value)), production: false, testMode: false);
            Assert.AreEqual(expected, config.MetricsPort);
        }

        [TestMethod]
        public void Environment_UnknownValueThrows()
        {
            Assert.ThrowsException<InvalidOperationException>(() => AppConfig.IsProductionEnv("Staging"));
        }

        [TestMethod]
        public void From_ReadsKeys()
        {
            AppConfig config = AppConfig.From(Config((AppConfig.BotTokenKey, "bot"), (AppConfig.HenrikKeyKey, "henrik"), (AppConfig.SqliteKey, "Data Source=x.db;")), production: true, testMode: false);

            Assert.IsTrue(config.IsProduction);
            Assert.AreEqual("bot", config.BotToken);
            Assert.AreEqual("henrik", config.HenrikApiKey);
            Assert.AreEqual("Data Source=x.db;", config.Sqlite);
        }

        [TestMethod]
        public void From_TrimsValues()
        {
            // A CRLF env file sourced by the nohup fallback leaves a trailing \r on every value.
            AppConfig config = AppConfig.From(Config((AppConfig.BotTokenKey, "bot\r"), (AppConfig.HenrikKeyKey, " henrik ")), production: true, testMode: false);

            Assert.AreEqual("bot", config.BotToken);
            Assert.AreEqual("henrik", config.HenrikApiKey);
        }

        [TestMethod]
        public void From_SqliteDefaultsInCode()
        {
            AppConfig config = AppConfig.From(Config((AppConfig.BotTokenKey, "a"), (AppConfig.HenrikKeyKey, "b")), production: false, testMode: false);

            Assert.AreEqual(AppConfig.DefaultSqlite, config.Sqlite);
        }

        [DataTestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("   ")]
        public void From_MissingOrBlankKey_ThrowsNamingKeysButNoValues(string? blank)
        {
            InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(() =>
                AppConfig.From(Config((AppConfig.BotTokenKey, "super-secret-value"), (AppConfig.HenrikKeyKey, blank)), production: true, testMode: false));

            StringAssert.Contains(ex.Message, AppConfig.HenrikKeyKey);
            Assert.IsFalse(ex.Message.Contains(AppConfig.BotTokenKey), "a present key must not be reported as missing");
            Assert.IsFalse(ex.Message.Contains("super-secret-value"), "values must never appear in the message");
        }

        [TestMethod]
        public void From_TestModeNeedsNoSecrets()
        {
            AppConfig config = AppConfig.From(Config(), production: false, testMode: true);

            Assert.IsNull(config.BotToken);
            Assert.IsNull(config.HenrikApiKey);
        }

        [TestMethod]
        public void EnvironmentVariable_MapsToKey()
        {
            // VALORANTAPP_Discord__BotToken is how the systemd EnvironmentFile (and later a Kubernetes Secret) sets Discord:BotToken.
            const string name = AppConfig.Prefix + "Discord__BotToken";
            Environment.SetEnvironmentVariable(name, "fake-token");
            try
            {
                IConfiguration config = new ConfigurationBuilder().AddEnvironmentVariables(AppConfig.Prefix).Build();

                Assert.AreEqual("fake-token", config[AppConfig.BotTokenKey]);
            }
            finally
            {
                Environment.SetEnvironmentVariable(name, null);
            }
        }

        [TestMethod]
        public void OutboxEnabled_DefaultsToTrue_ExplicitFalseTurnsItOff_InvalidIsFalse()
        {
            AppConfig defaultConfig = AppConfig.From(Config((AppConfig.BotTokenKey, "a"), (AppConfig.HenrikKeyKey, "b")), production: false, testMode: false);
            Assert.IsTrue(defaultConfig.OutboxEnabled, "#300: on by default when the key is absent");

            AppConfig testModeConfig = AppConfig.From(Config(), production: false, testMode: true);
            Assert.IsFalse(testModeConfig.OutboxEnabled, "test mode (replay, out-of-process E2E) posts directly unless the key says otherwise");

            AppConfig enabledConfig = AppConfig.From(Config((AppConfig.BotTokenKey, "a"), (AppConfig.HenrikKeyKey, "b"), (AppConfig.OutboxEnabledKey, "true")), production: false, testMode: false);
            Assert.IsTrue(enabledConfig.OutboxEnabled);

            AppConfig disabledConfig = AppConfig.From(Config((AppConfig.BotTokenKey, "a"), (AppConfig.HenrikKeyKey, "b"), (AppConfig.OutboxEnabledKey, "false")), production: false, testMode: false);
            Assert.IsFalse(disabledConfig.OutboxEnabled);

            AppConfig invalidConfig = AppConfig.From(Config((AppConfig.BotTokenKey, "a"), (AppConfig.HenrikKeyKey, "b"), (AppConfig.OutboxEnabledKey, "not-a-bool")), production: false, testMode: false);
            Assert.IsFalse(invalidConfig.OutboxEnabled);
        }
    }
}
