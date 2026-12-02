using System.Data;
using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlSession
{
    private readonly MySqlConnection? TransactionObserver;

    public async Task<TransactionState> ReadTransactionStateAsync(CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        if (TransactionObserver is null)
        {
            return TransactionState.Unknown;
        }

        // Inspect from another connection so ROW_COUNT(), FOUND_ROWS(), and warnings remain available to the editor.
        if (TransactionObserver.State != ConnectionState.Open)
        {
            await TransactionObserver.CloseAsync().ConfigureAwait(false);
            await TransactionObserver.OpenAsync(Token).ConfigureAwait(false);
        }

        await using var Command = new MySqlCommand("""
            SELECT CASE WHEN trx.XA_STATE IN ('ACTIVE', 'IDLE', 'PREPARED') THEN NULL
                        WHEN trx.STATE = 'ACTIVE' THEN 1 ELSE 0 END
            FROM performance_schema.threads AS t
            LEFT JOIN performance_schema.events_transactions_current AS trx ON trx.THREAD_ID = t.THREAD_ID
            WHERE t.PROCESSLIST_ID = @session AND t.INSTRUMENTED = 'YES'
              AND EXISTS (SELECT 1 FROM performance_schema.setup_instruments WHERE NAME = 'transaction' AND ENABLED = 'YES')
              AND (SELECT COUNT(*) FROM performance_schema.setup_consumers WHERE ENABLED = 'YES'
                   AND NAME IN ('global_instrumentation', 'thread_instrumentation', 'events_transactions_current')) = 3;
            """, TransactionObserver) { CommandTimeout = 3 };
        Command.Parameters.AddWithValue("@session", Connection.ServerThread);
        var State = await Command.ExecuteScalarAsync(Token).ConfigureAwait(false);
        return State is null or DBNull ? TransactionState.Unknown :
            Convert.ToInt32(State) == 1 ? TransactionState.Open : TransactionState.None;
    }

    public async Task EndTransactionAsync(bool Commit, CancellationToken Token)
    {
        // Explicit modifiers override completion_type, which can otherwise chain or disconnect the session.
        await using var Command = new MySqlCommand(Commit ? "COMMIT AND NO CHAIN NO RELEASE;" :
            "ROLLBACK AND NO CHAIN NO RELEASE;", Connection);
        await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
    }
}
