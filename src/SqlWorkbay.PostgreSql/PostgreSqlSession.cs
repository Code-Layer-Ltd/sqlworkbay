using System.Data;
using Npgsql;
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
            var observer = options.CreateConnection(connection.Database);
            return new DbQuerySession(connection, connection.Database,
                cancellationToken => ReadTransactionStateAsync(connection, observer, cancellationToken),
                connection.ServerVersion, useAsync: true, transactionObserver: observer);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<TransactionState> ReadTransactionStateAsync(NpgsqlConnection connection,
        NpgsqlConnection observer, CancellationToken cancellationToken)
    {
        // A SELECT on the query connection can establish the user's transaction snapshot.
        if (observer.State != ConnectionState.Open)
        {
            await observer.CloseAsync().ConfigureAwait(false);
            await observer.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        using var command = new NpgsqlCommand("SELECT state FROM pg_catalog.pg_stat_activity WHERE pid = $1;", observer)
        {
            CommandTimeout = 3
        };
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = connection.ProcessID });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) switch
        {
            "idle" => TransactionState.None,
            "idle in transaction" => TransactionState.Open,
            "idle in transaction (aborted)" => TransactionState.RollbackOnly,
            _ => TransactionState.Unknown
        };
    }
}
