namespace ValorantApp.Database.Extensions
{
    /// <summary>
    /// Connection settings for the DAO classes. The SQLite default comes from AppConfig
    /// (read lazily on first use), but can be overridden, e.g. by tests.
    /// </summary>
    public static class DbSettings
    {
        private static string? _sqlite;
        private static string? _sqlServer;

        /// <summary>SQLite connection string (source of truth for reads).</summary>
        public static string Sqlite
        {
            get => _sqlite ??= AppConfig.Current.Sqlite;
            set => _sqlite = value;
        }

        /// <summary>
        /// SQL Server connection string (dual writes + heatmap tables). Only readable when
        /// <see cref="SqlServerEnabled"/> is true; otherwise the getter throws (fail closed), so a DAO that forgets its
        /// SqlServerEnabled check can never connect to a real server from tests or test mode.
        /// </summary>
        public static string SqlServer
        {
            get
            {
                if (!SqlServerEnabled)
                {
                    throw new InvalidOperationException("SQL Server access is disabled (DbSettings.SqlServerEnabled = false); the caller must check SqlServerEnabled before using the connection string.");
                }

                // No configured source any more (#175, #195): only tests set it, through SqlServerContainer.
                return _sqlServer ?? throw new InvalidOperationException("SQL Server connection string is not set.");
            }
            set => _sqlServer = value;
        }

        /// <summary>
        /// When false, every SQL Server write is skipped (dual writes) or becomes a no-op (SQL Server only
        /// tables, which return false/0). Off by default since #175: the bot runs on SQLite only. Only tests turn it on,
        /// through SqlServerContainer, until the SQL Server code is deleted.
        /// </summary>
        public static bool SqlServerEnabled { get; set; }
    }
}
