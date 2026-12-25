using Microsoft.Data.Sqlite;
using System.Text;

namespace ValorantApp.Database.Extensions
{
    public interface ITable
    {
        static bool CreateTables(string connectionString)
        {
            try
            {
                StringBuilder createTableQuery = new StringBuilder();
                using SqliteConnection connection = new SqliteConnection(connectionString);
                connection.Open();

                createTableQuery.AppendLine(ValorantUsersExtension.CreateTable());
                createTableQuery.AppendLine(MatchStatsExtension.CreateTable());
                createTableQuery.AppendLine(MatchesExtension.CreateTable());
                createTableQuery.AppendLine(ValorantChannelMappingsExtension.CreateTable());
                createTableQuery.AppendLine(OutboxExtension.CreateTable());
                createTableQuery.AppendLine(DailyReportStatusExtension.CreateTable());


                using SqliteCommand createTableCommand = new SqliteCommand(createTableQuery.ToString(), connection);
                createTableCommand.ExecuteNonQuery();

                ValorantUsersExtension.EnsureColumns(connection);
                OutboxExtension.EnsureColumns(connection);
                MatchStatsExtension.EnsureColumns(connection);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Exception when making tables.");
                return false;
            }
            return true;
        }

        // find a way to make this static or force all other tabls to make this method
        string CreateTable();

        // TODO: refactor to add interface methods
        // Want a insert / update row, add cache, refresh cache
    }
}
