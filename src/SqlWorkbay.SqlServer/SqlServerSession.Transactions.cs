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

    public Task<TransactionState> ReadTransactionStateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected || GetOpenConnection is null || CurrentTransaction is null)
        {
            return Task.FromResult(TransactionState.Unknown);
        }

        try
        {
            var innerConnection = GetOpenConnection.Invoke(_connection, null);
            return Task.FromResult(CurrentTransaction.GetValue(innerConnection) is null ? TransactionState.None : TransactionState.Open);
        }
        catch (TargetInvocationException)
        {
            return Task.FromResult(TransactionState.Unknown);
        }
    }

    public async Task EndTransactionAsync(bool commit, CancellationToken cancellationToken)
    {
        using var command = new SqlCommand(commit ? "COMMIT TRANSACTION;" : "ROLLBACK TRANSACTION;", _connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
