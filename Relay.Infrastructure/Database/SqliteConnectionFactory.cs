using Microsoft.Data.Sqlite;

namespace Relay.Infrastructure.Database;

public static class SqliteConnectionFactory
{
    private const int DefaultTimeoutSeconds = 5;

    public static SqliteConnection Create(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var builder = new SqliteConnectionStringBuilder(connectionString)
        {
            DefaultTimeout = DefaultTimeoutSeconds
        };
        return new SqliteConnection(builder.ToString());
    }
}
