using System.Data;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;
using static SqlWorkbay.SqlServer.SqlServerLanguage;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerSession
{
    public async Task<SqlServerResultEdit> PrepareResultEditAsync(IReadOnlyList<ResultColumnOrigin?> Origins,
        ResultRow Row, int Ordinal, CancellationToken Token)
    {
        if (Origins[Ordinal] is not { Database: { } Database } Target)
        {
            throw new InvalidOperationException("The selected cell has no verified source table column.");
        }

        var Table = new DatabaseObject(Target.Schema, Target.Table, DatabaseObjectKind.Table, Database);
        var Columns = await ReadEditMetadataAsync(Table, Token).ConfigureAwait(false);
        var ColumnValue = Columns.SingleOrDefault(ColumnArgument => ColumnArgument.Name == Target.Column);
        if (ColumnValue is null || !SqlServerResultEdit.IsSupported(ColumnValue, AllowLegacyText: true) || Row.IsTruncated(Ordinal) ||
            ColumnValue is { KeyOrdinal: > 0 } or { Identity: true } or { Computed: true } or { Generated: not 0 } or
            { Hidden: true } or { Type: "timestamp" or "rowversion" })
        {
            throw new InvalidOperationException("This cell is read-only. Edit an ordinary projected column with a complete primary key.");
        }

        var KeyColumns = Columns.Where(Item => Item.KeyOrdinal > 0).OrderBy(Item => Item.KeyOrdinal).ToArray();
        if (KeyColumns.Length == 0)
        {
            throw new InvalidOperationException("Grid editing requires a primary key.");
        }

        var Keys = new List<(SqlServerColumn, string)>(KeyColumns.Length + 1);
        foreach (var Key in KeyColumns)
        {
            if (!TryAddKey(Key))
            {
                throw new InvalidOperationException($"Project the complete primary key to edit a result row. Key column {Key.Name} is unavailable.");
            }
        }
        if (Columns.FirstOrDefault(Item => Item.Type is "timestamp" or "rowversion") is { } Version)
        {
            _ = TryAddKey(Version);
        }

        return new SqlServerResultEdit(Target, ColumnValue, Row[Ordinal], Keys);

        bool TryAddKey(SqlServerColumn Key)
        {
            int KeyOrdinal = -1;
            for (int Index = 0; Index < Origins.Count; Index++)
            {
                if (Origins[Index] == Target with { Column = Key.Name })
                {
                    if (KeyOrdinal >= 0)
                    {
                        return false;
                    }
                    KeyOrdinal = Index;
                }
            }
            if (KeyOrdinal < 0 || !SqlServerResultEdit.IsSupported(Key) || Row.IsTruncated(KeyOrdinal) || Row[KeyOrdinal] is not { } Value)
            {
                return false;
            }
            Keys.Add((Key, Value));
            return true;
        }
    }

    public async Task<bool> ApplyResultUpdatesAsync(IReadOnlyList<SqlServerResultUpdate> Updates, Action<SqlServerResultUpdate> RowApplied,
        CancellationToken Token, Action<SqlServerResultUpdate, ResultRow> RowReadBack)
    {
        var Metadata = new Dictionary<DatabaseObject, IReadOnlyList<SqlServerColumn>>();
        bool PendingInTransaction = false;
        foreach (var Update in Updates)
        {
            if (!Metadata.TryGetValue(Update.Table, out var Columns))
            {
                Columns = await ReadEditMetadataAsync(Update.Table, Token).ConfigureAwait(false);
                Metadata.Add(Update.Table, Columns);
            }
            if (Update.Changes.Any(Change => !Columns.Contains(((SqlServerResultEdit)Change.Edit).Column)) ||
                Update.First.Keys.Any(Key => !Columns.Contains(Key.Column)) ||
                Update.First.Keys.Count(Key => Key.Column.KeyOrdinal > 0) != Columns.Count(Column => Column.KeyOrdinal > 0))
            {
                throw new InvalidOperationException("The source table changed. Rerun the query before applying edits.");
            }
        }

        foreach (var Update in Updates)
        {
            Token.ThrowIfCancellationRequested();
            await using var State = new SqlCommand("SELECT @@TRANCOUNT, XACT_STATE(), @@OPTIONS & 2;", Connection);
            bool UseOwnTransaction;
            await using (var Reader = await State.ExecuteReaderAsync(CommandBehavior.SingleRow, Token).ConfigureAwait(false))
            {
                if (!await Reader.ReadAsync(Token).ConfigureAwait(false) || Reader.GetInt16(1) < 0)
                {
                    throw new InvalidOperationException("The current transaction cannot accept grid updates. Roll it back before editing.");
                }
                UseOwnTransaction = Reader.GetInt32(0) == 0 && Reader.GetInt32(2) == 0;
            }

            await using var Transaction = UseOwnTransaction
                ? (SqlTransaction)await Connection.BeginTransactionAsync(Token).ConfigureAwait(false) : null;
            bool WriteStarted = false, WriteConfirmed = false, CommitStarted = false;
            try
            {
                string Nonce = Guid.NewGuid().ToString("N");
                string Sql = "DECLARE @SqlWorkbayAffected table (value bit NOT NULL);\r\n" + Update.UpdateSql +
                    $"\r\nSELECT N'{Nonce}' AS [__sqlworkbay_edit], COUNT_BIG(*) FROM @SqlWorkbayAffected;";
                await using var Command = EditCommand(Update, Sql, Transaction);
                WriteStarted = true;
                long? Affected = await ReadAffectedAsync(Command, Nonce, Token).ConfigureAwait(false);
                if (Affected == 0)
                {
                    WriteStarted = false;
                    throw new InvalidOperationException("The original row or values changed. Rerun the query to refresh it.");
                }
                if (Affected != 1)
                {
                    throw new InvalidOperationException("SQL Server could not verify a single target row.");
                }

                if (Transaction is null)
                {
                    PendingInTransaction = true;
                    WriteConfirmed = true;
                    RowApplied(Update);
                }
                await using var Readback = EditCommand(Update, Update.ReadbackSql, Transaction);
                ResultRow Row;
                await using (var Reader = await Readback.ExecuteReaderAsync(CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, Token)
                    .ConfigureAwait(false))
                {
                    if (!await Reader.ReadAsync(Token).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException("The stored values could not be read back. Rerun the query to refresh the grid.");
                    }
                    Row = await ReadRowAsync(Reader, Enumerable.Range(0, Reader.FieldCount).Select(Reader.GetDataTypeName).ToArray(), Token)
                        .ConfigureAwait(false);
                }
                if (Transaction is not null)
                {
                    CommitStarted = true;
                    await Transaction.CommitAsync(Token).ConfigureAwait(false);
                    WriteConfirmed = true;
                    RowApplied(Update);
                }
                RowReadBack(Update, Row);
            }
            catch (Exception Error)
            {
                bool RolledBack = false;
                if (Transaction is { Connection: not null })
                {
                    try
                    {
                        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await Transaction.RollbackAsync(Timeout.Token).ConfigureAwait(false);
                        RolledBack = true;
                    }
                    catch
                    {
                        Usable = false;
                    }
                }
                if (WriteStarted && !WriteConfirmed && (!RolledBack || CommitStarted))
                {
                    throw new SqlServerEditOutcomeException(Error);
                }
                throw;
            }
        }
        return PendingInTransaction;
    }

    private async Task<IReadOnlyList<SqlServerColumn>> ReadEditMetadataAsync(DatabaseObject Table, CancellationToken Token,
        string TriggerEvent = "UPDATE")
    {
        string Prefix = QuoteIdentifier(Table.DatabaseName) + ".sys.";
        string Sql = SqlServerCatalog.ColumnsSql.Replace("sys.", Prefix, StringComparison.Ordinal) +
            $" AND o.type = 'U' AND NOT EXISTS (SELECT 1 FROM {Prefix}triggers AS tr " +
            $"JOIN {Prefix}trigger_events AS te ON te.object_id = tr.object_id " +
            $"WHERE tr.parent_id = o.object_id AND tr.is_disabled = 0 AND tr.is_instead_of_trigger = 1 AND te.type_desc = '{TriggerEvent}') " +
            "ORDER BY c.column_id;";
        await using var Command = new SqlCommand(Sql, Connection) { CommandTimeout = 10 };
        SqlServerCatalog.AddObjectParameters(Command, Table);
        return await SqlServerCatalog.ReadCommandAsync(Command, SqlServerCatalog.ReadColumn, Token).ConfigureAwait(false);
    }

    private SqlCommand EditCommand(SqlServerResultUpdate Update, string Sql, SqlTransaction? Transaction)
    {
        var Command = new SqlCommand(Sql, Connection, Transaction);
        foreach (var Parameter in Update.Parameters)
        {
            Command.Parameters.Add(Parameter.MakeParameter());
        }
        return Command;
    }

    private static async Task<long?> ReadAffectedAsync(SqlCommand Command, string Nonce, CancellationToken Token)
    {
        long? Affected = null;
        await using var Reader = await Command.ExecuteReaderAsync(Token).ConfigureAwait(false);
        do
        {
            if (Reader.FieldCount == 2 && Reader.GetName(0) == "__sqlworkbay_edit" && Reader.GetFieldType(0) == typeof(string) &&
                Reader.GetFieldType(1) == typeof(long) && await Reader.ReadAsync(Token).ConfigureAwait(false) &&
                !await Reader.IsDBNullAsync(0, Token).ConfigureAwait(false) && Reader.GetString(0) == Nonce)
            {
                Affected = Reader.GetInt64(1);
            }
        }
        while (await Reader.NextResultAsync(Token).ConfigureAwait(false));
        return Affected;
    }
}

public sealed class SqlServerEditOutcomeException(Exception Cause)
    : ResultUpdateOutcomeException($"The server outcome for a row update is unknown. Rerun the query and verify the row before editing again. {Cause.Message}", Cause);
