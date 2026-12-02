using System.Data;
using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlSession
{
    private readonly MySqlConnection _transactionObserver;

    public async Task<TransactionState> ReadTransactionStateAsync(CancellationToken cancellationToken)
    {
        // Inspect from another connection so ROW_COUNT(), FOUND_ROWS(), and warnings remain available to the editor.
        if (_transactionObserver.State != ConnectionState.Open)
        {
            await _transactionObserver.CloseAsync().ConfigureAwait(false);
            await _transactionObserver.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        using var command = new MySqlCommand("""
            SELECT CASE WHEN trx.XA_STATE IN ('ACTIVE', 'IDLE', 'PREPARED') THEN NULL
                        WHEN trx.STATE = 'ACTIVE' THEN 1 ELSE 0 END
            FROM performance_schema.threads AS t
            LEFT JOIN performance_schema.events_transactions_current AS trx ON trx.THREAD_ID = t.THREAD_ID
            WHERE t.PROCESSLIST_ID = @session AND t.INSTRUMENTED = 'YES'
              AND EXISTS (SELECT 1 FROM performance_schema.setup_instruments WHERE NAME = 'transaction' AND ENABLED = 'YES')
              AND (SELECT COUNT(*) FROM performance_schema.setup_consumers WHERE ENABLED = 'YES'
                   AND NAME IN ('global_instrumentation', 'thread_instrumentation', 'events_transactions_current')) = 3;
            """, _transactionObserver) { CommandTimeout = 3 };
        command.Parameters.AddWithValue("@session", _connection.ServerThread);
        var state = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return state is null or DBNull ? TransactionState.Unknown :
            Convert.ToInt32(state) == 1 ? TransactionState.Open : TransactionState.None;
    }

    public async Task EndTransactionAsync(bool commit, CancellationToken cancellationToken)
    {
        // Explicit modifiers override completion_type, which can otherwise chain or disconnect the session.
        using var command = new MySqlCommand(commit ? "COMMIT AND NO CHAIN NO RELEASE;" :
            "ROLLBACK AND NO CHAIN NO RELEASE;", _connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
