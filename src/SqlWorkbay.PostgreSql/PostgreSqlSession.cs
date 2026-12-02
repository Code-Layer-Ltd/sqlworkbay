using System.Data;
using Npgsql;
using SqlWorkbay.Core;

namespace SqlWorkbay.PostgreSql;

public static class PostgreSqlSession
{
    public static async Task<IDatabaseSession> ConnectAsync(PostgreSqlConnectionOptions Options, string? Database, CancellationToken Token)
    {
        var Connection = Options.CreateConnection(Database);
        try
        {
            await Connection.OpenAsync(Token).ConfigureAwait(false);
            var Observer = Options.CreateConnection(Connection.Database);
            return new DbQuerySession(Connection, Connection.Database,
                Token => ReadTransactionStateAsync(Connection, Observer, Token),
                Connection.ServerVersion, UseAsync: true, TransactionObserver: Observer);
        }
        catch
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<TransactionState> ReadTransactionStateAsync(NpgsqlConnection Connection,
        NpgsqlConnection Observer, CancellationToken Token)
    {
        // A SELECT on the query connection can establish the user's transaction snapshot.
        if (Observer.State != ConnectionState.Open)
        {
            await Observer.CloseAsync().ConfigureAwait(false);
            await Observer.OpenAsync(Token).ConfigureAwait(false);
        }

        await using var Command = new NpgsqlCommand("SELECT state FROM pg_catalog.pg_stat_activity WHERE pid = $1;", Observer)
        {
            CommandTimeout = 3
        };
        Command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = Connection.ProcessID });
        return await Command.ExecuteScalarAsync(Token).ConfigureAwait(false) switch
        {
            "idle" => TransactionState.None,
            "idle in transaction" => TransactionState.Open,
            "idle in transaction (aborted)" => TransactionState.RollbackOnly,
            _ => TransactionState.Unknown
        };
    }
}
