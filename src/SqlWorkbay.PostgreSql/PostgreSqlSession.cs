using SqlWorkbay.Core;

namespace SqlWorkbay.PostgreSql;

public static class PostgreSqlSession
{
    public static async Task<IDatabaseSession> ConnectAsync(PostgreSqlConnectionOptions options, string? database, CancellationToken token)
    {
        var connection = options.CreateConnection(database);
        try
        {
            await connection.OpenAsync(token).ConfigureAwait(false);
            return new DbQuerySession(connection, connection.Database, connection.ServerVersion, useAsync: true);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
