using System.Data;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;
using static SqlWorkbay.SqlServer.SqlServerLanguage;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerSession
{
    public async Task<SqlServerResultEdit> PrepareResultEditAsync(IReadOnlyList<ResultColumnOrigin?> origins,
        ResultRow row, int ordinal, CancellationToken token)
    {
        if (origins[ordinal] is not { Database: { } database } target)
        {
            throw new InvalidOperationException("The selected cell has no verified source table column.");
        }

        var table = new DatabaseObject(target.Schema, target.Table, DatabaseObjectKind.Table, database);
        var columns = await ReadEditMetadataAsync(table, token).ConfigureAwait(false);
        var column = columns.SingleOrDefault(column => column.Name == target.Column);
        if (column is null || !SqlServerResultEdit.IsSupported(column) || row.IsTruncated(ordinal) ||
            column is { KeyOrdinal: > 0 } or { Identity: true } or { Computed: true } or { Generated: not 0 } or
                { Hidden: true } or { Type: "timestamp" or "rowversion" })
        {
            throw new InvalidOperationException("This cell is read-only. Edit an ordinary projected column with a complete primary key.");
        }

        var keyColumns = columns.Where(item => item.KeyOrdinal > 0).OrderBy(item => item.KeyOrdinal).ToArray();
        if (keyColumns.Length == 0)
        {
            throw new InvalidOperationException("Grid editing requires a primary key.");
        }

        var keys = new List<(SqlServerColumn, string)>(keyColumns.Length + 1);
        foreach (var key in keyColumns)
        {
            if (!TryAddKey(key))
            {
                throw new InvalidOperationException($"Project the complete primary key to edit a result row. Key column {key.Name} is unavailable.");
            }
        }
        if (columns.FirstOrDefault(item => item.Type is "timestamp" or "rowversion") is { } version)
        {
            _ = TryAddKey(version);
        }

        return new SqlServerResultEdit(target, column, row[ordinal], keys);

        bool TryAddKey(SqlServerColumn key)
        {
            int keyOrdinal = -1;
            for (int index = 0; index < origins.Count; index++)
            {
                if (origins[index] == target with { Column = key.Name })
                {
                    if (keyOrdinal >= 0)
                    {
                        return false;
                    }
                    keyOrdinal = index;
                }
            }
            if (keyOrdinal < 0 || !SqlServerResultEdit.IsSupported(key) || row.IsTruncated(keyOrdinal) || row[keyOrdinal] is not { } value)
            {
                return false;
            }
            keys.Add((key, value));
            return true;
        }
    }

    public async Task<bool> ApplyResultUpdatesAsync(IReadOnlyList<SqlServerResultUpdate> updates, Action<SqlServerResultUpdate> rowApplied,
        CancellationToken token, Action<SqlServerResultUpdate, ResultRow> rowReadBack)
    {
        var metadata = new Dictionary<DatabaseObject, IReadOnlyList<SqlServerColumn>>();
        bool pendingInTransaction = false;
        foreach (var update in updates)
        {
            if (!metadata.TryGetValue(update.Table, out var columns))
            {
                columns = await ReadEditMetadataAsync(update.Table, token).ConfigureAwait(false);
                metadata.Add(update.Table, columns);
            }
            if (update.Changes.Any(change => !columns.Contains(((SqlServerResultEdit)change.Edit).Column)) ||
                update.First.Keys.Any(key => !columns.Contains(key.Column)) ||
                update.First.Keys.Count(key => key.Column.KeyOrdinal > 0) != columns.Count(column => column.KeyOrdinal > 0))
            {
                throw new InvalidOperationException("The source table changed. Rerun the query before applying edits.");
            }
        }

        foreach (var update in updates)
        {
            token.ThrowIfCancellationRequested();
            using var state = new SqlCommand("SELECT @@TRANCOUNT, XACT_STATE(), @@OPTIONS & 2;", _connection);
            bool useOwnTransaction;
            await using (var reader = await state.ExecuteReaderAsync(CommandBehavior.SingleRow, token).ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.GetInt16(1) < 0)
                {
                    throw new InvalidOperationException("The current transaction cannot accept grid updates. Roll it back before editing.");
                }
                useOwnTransaction = reader.GetInt32(0) == 0 && reader.GetInt32(2) == 0;
            }

            await using var transaction = useOwnTransaction
                ? (SqlTransaction)await _connection.BeginTransactionAsync(token).ConfigureAwait(false) : null;
            bool writeStarted = false, writeConfirmed = false, commitStarted = false;
            try
            {
                string nonce = Guid.NewGuid().ToString("N");
                string sql = "DECLARE @SqlWorkbayAffected table (value bit NOT NULL);\r\n" + update.UpdateSql +
                    $"\r\nSELECT N'{nonce}' AS [__sqlworkbay_edit], COUNT_BIG(*) FROM @SqlWorkbayAffected;";
                using var command = EditCommand(update, sql, transaction);
                writeStarted = true;
                long? affected = await ReadAffectedAsync(command, nonce, token).ConfigureAwait(false);
                if (affected == 0)
                {
                    writeStarted = false;
                    throw new InvalidOperationException("The original row or values changed. Rerun the query to refresh it.");
                }
                if (affected != 1)
                {
                    throw new InvalidOperationException("SQL Server could not verify a single target row.");
                }

                if (transaction is null)
                {
                    pendingInTransaction = true;
                    writeConfirmed = true;
                    rowApplied(update);
                }
                using var readback = EditCommand(update, update.ReadbackSql, transaction);
                ResultRow row;
                await using (var reader = await readback.ExecuteReaderAsync(CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, token)
                    .ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException("The stored values could not be read back. Rerun the query to refresh the grid.");
                    }
                    row = await ReadRowAsync(reader, Enumerable.Range(0, reader.FieldCount).Select(reader.GetDataTypeName).ToArray(), token)
                        .ConfigureAwait(false);
                }
                if (transaction is not null)
                {
                    commitStarted = true;
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                    writeConfirmed = true;
                    rowApplied(update);
                }
                rowReadBack(update, row);
            }
            catch (Exception exception)
            {
                bool rolledBack = false;
                if (transaction is { Connection: not null })
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await transaction.RollbackAsync(timeout.Token).ConfigureAwait(false);
                        rolledBack = true;
                    }
                    catch
                    {
                        _usable = false;
                    }
                }
                if (writeStarted && !writeConfirmed && (!rolledBack || commitStarted))
                {
                    throw new SqlServerEditOutcomeException(exception);
                }
                throw;
            }
        }
        return pendingInTransaction;
    }

    private async Task<IReadOnlyList<SqlServerColumn>> ReadEditMetadataAsync(DatabaseObject table, CancellationToken token)
    {
        string prefix = QuoteIdentifier(table.DatabaseName) + ".sys.";
        string sql = SqlServerCatalog.ColumnsSql.Replace("sys.", prefix, StringComparison.Ordinal) +
            $" AND o.type = 'U' AND NOT EXISTS (SELECT 1 FROM {prefix}triggers AS tr " +
            $"JOIN {prefix}trigger_events AS te ON te.object_id = tr.object_id " +
            "WHERE tr.parent_id = o.object_id AND tr.is_disabled = 0 AND tr.is_instead_of_trigger = 1 AND te.type_desc = 'UPDATE') " +
            "ORDER BY c.column_id;";
        using var command = new SqlCommand(sql, _connection) { CommandTimeout = 10 };
        SqlServerCatalog.AddObjectParameters(command, table);
        return await SqlServerCatalog.ReadCommandAsync(command, SqlServerCatalog.ReadColumn, token).ConfigureAwait(false);
    }

    private SqlCommand EditCommand(SqlServerResultUpdate update, string sql, SqlTransaction? transaction)
    {
        var command = new SqlCommand(sql, _connection, transaction);
        foreach (var parameter in update.Parameters)
        {
            command.Parameters.Add(parameter.MakeParameter());
        }
        return command;
    }

    private static async Task<long?> ReadAffectedAsync(SqlCommand command, string nonce, CancellationToken token)
    {
        long? affected = null;
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        do
        {
            if (reader.FieldCount == 2 && reader.GetName(0) == "__sqlworkbay_edit" && reader.GetFieldType(0) == typeof(string) &&
                reader.GetFieldType(1) == typeof(long) && await reader.ReadAsync(token).ConfigureAwait(false) &&
                !reader.IsDBNull(0) && reader.GetString(0) == nonce)
            {
                affected = reader.GetInt64(1);
            }
        }
        while (await reader.NextResultAsync(token).ConfigureAwait(false));
        return affected;
    }
}

public sealed class SqlServerEditOutcomeException(Exception cause)
    : Exception($"The server outcome for a row update is unknown. Rerun the query and verify the row before editing again. {cause.Message}", cause);
