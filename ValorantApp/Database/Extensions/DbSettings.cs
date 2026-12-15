namespace ValorantApp.Database.Extensions
{
    /// <summary>
    /// Connection settings for the DAO classes. The SQLite default comes from AppConfig
    /// (read lazily on first use), but can be overridden, e.g. by tests.
    /// </summary>
    public static class DbSettings
    {
        private static string? _sqlite;

        /// <summary>SQLite connection string.</summary>
        public static string Sqlite
        {
            get => _sqlite ??= AppConfig.Current.Sqlite;
            set => _sqlite = value;
        }
    }
}
