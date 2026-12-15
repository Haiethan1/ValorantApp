namespace ValorantApp.Database.Extensions
{
    public abstract class BaseTable : ITable
    {
        protected static string connectionString => DbSettings.Sqlite;

        public BaseTable()
        {
        }

        public string CreateTable()
        {
            throw new NotImplementedException();
        }
    }
}
