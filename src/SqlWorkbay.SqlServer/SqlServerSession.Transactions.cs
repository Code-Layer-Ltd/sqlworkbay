using System.Reflection;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerSession : ITransactionSession
{
    // SqlClient tracks transaction changes from the server. Reading the tracked transaction avoids
    // a SQL probe that would overwrite session values such as @@ROWCOUNT and @@ERROR.
    // The smoke checks cover this driver integration. A missing member leaves the status unknown.
    private const BindingFlags InternalInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly MethodInfo? GetOpenConnection = typeof(SqlConnection).GetMethod("GetOpenTdsConnection", InternalInstance, Type.EmptyTypes);
    private static readonly PropertyInfo? CurrentTransaction = GetOpenConnection?.ReturnType.GetProperty("CurrentTransaction", InternalInstance);

    public Task<TransactionState> ReadTransactionStateAsync(CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        if (!IsConnected || GetOpenConnection is null || CurrentTransaction is null)
        {
            return Task.FromResult(TransactionState.Unknown);
        }

        try
        {
            var InnerConnection = GetOpenConnection.Invoke(Connection, null);
            return Task.FromResult(CurrentTransaction.GetValue(InnerConnection) is null ? TransactionState.None : TransactionState.Open);
        }
        catch (TargetInvocationException)
        {
            return Task.FromResult(TransactionState.Unknown);
        }
    }

    public async Task EndTransactionAsync(bool Commit, CancellationToken Token)
    {
        await using var Command = new SqlCommand(Commit ? "COMMIT TRANSACTION;" : "ROLLBACK TRANSACTION;", Connection);
        await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
    }
}
