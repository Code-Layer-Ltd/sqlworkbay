using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.RDSDataService.Model;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.RdsData;

internal sealed class RdsDataSession(RdsDataConnection Connection, string Database, string Version, SqlDialect Dialect) :
    IDatabaseSession
{
    private static readonly JsonSerializerOptions ArrayJson = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
    private static readonly HashSet<string> TransactionCommands = new(
        ["BEGIN", "COMMIT", "ROLLBACK", "ABORT", "END", "SAVEPOINT", "XA"], StringComparer.OrdinalIgnoreCase);
    private bool Disposed;

    public string ServerVersion => Version;
    public string? CurrentDatabase => IsConnected ? Database : null;
    public bool IsConnected => !Volatile.Read(ref Disposed);

    public Task ChangeDatabaseAsync(string Target, CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(!IsConnected, this);
        if (!string.Equals(Target, Database, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Choose the database when opening this AWS RDS Data API connection.");
        }
        return Task.CompletedTask;
    }

    public async Task<QuerySummary> ExecuteAsync(string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int? DefaultSelectLimit = null)
    {
        Token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(!IsConnected, this);
        ValidateStatement(Sql, Token);
        var Response = await Connection.RunAsync(Sql, Token).ConfigureAwait(false);
        Token.ThrowIfCancellationRequested();

        var Records = Response.Records ?? [];
        var Metadata = Response.ColumnMetadata ?? [];
        long? Affected = Response.NumberOfRecordsUpdated;
        if (Metadata.Count == 0 && Records.Count == 0)
        {
            return new QuerySummary(0, 0, Affected >= 0 ? Affected : null, false);
        }

        int ColumnCount = Metadata.Count > 0 ? Metadata.Count : Records[0].Count;
        int Columns = Math.Min(ColumnCount, DbQuerySession.ColumnLimit);
        var Names = Enumerable.Range(0, Columns).Select(Index => Index >= Metadata.Count
            ? $"Column {Index + 1}"
            : Metadata[Index].Label ?? Metadata[Index].Name ?? $"Column {Index + 1}").ToArray();
        await Publish(new ResultStarted(Names)).ConfigureAwait(false);
        bool Shortened = Columns < ColumnCount;
        foreach (var Batch in Records.Chunk(DbQuerySession.RowsPerBatch))
        {
            Token.ThrowIfCancellationRequested();
            var Rows = new ResultRow[Batch.Length];
            for (int Index = 0; Index < Batch.Length; Index++)
            {
                var Fields = Batch[Index];
                var Values = new string?[Columns];
                bool[]? Truncated = null;
                string?[]? FullValues = null;
                for (int Column = 0; Column < Columns; Column++)
                {
                    var Cell = DbQuerySession.FormatValue(ReadValue(Fields[Column]));
                    Values[Column] = Cell.Text;
                    if (Cell.Truncated)
                    {
                        (Truncated ??= new bool[Columns])[Column] = true;
                        Shortened = true;
                    }
                    if (Cell.Full is not null)
                    {
                        (FullValues ??= new string?[Columns])[Column] = Cell.Full;
                    }
                }
                Rows[Index] = new ResultRow(Values, Truncated, FullValues);
            }
            await Publish(new RowsReceived(Rows)).ConfigureAwait(false);
        }
        Token.ThrowIfCancellationRequested();
        await Publish(new ResultFinished(Records.Count, Shortened)).ConfigureAwait(false);
        return new QuerySummary(Records.Count, 1, Affected > 0 ? Affected : null, Shortened);
    }

    private void ValidateStatement(string Sql, CancellationToken Token)
    {
        var Tokens = Dialect.Tokenize(Sql, Token);
        int Start = SqlStatementLocator.NextCodeToken(Tokens, -1);
        while (SqlStatementLocator.SymbolAt(Sql, Tokens, Start) == ';')
        {
            Start = SqlStatementLocator.NextCodeToken(Tokens, Start);
        }
        if (Start >= Tokens.Length)
        {
            return;
        }
        var First = Sql.AsSpan(Tokens[Start].Start, Tokens[Start].Length);
        int Second = SqlStatementLocator.NextCodeToken(Tokens, Start);
        if (TransactionCommands.GetAlternateLookup<ReadOnlySpan<char>>().Contains(First) ||
            (SqlStatementLocator.IsWord(Sql, Tokens, Second, "TRANSACTION") &&
                (SqlStatementLocator.IsWord(Sql, Tokens, Start, "START") || SqlStatementLocator.IsWord(Sql, Tokens, Start, "PREPARE"))) ||
            (SqlStatementLocator.IsWord(Sql, Tokens, Start, "RELEASE") && SqlStatementLocator.IsWord(Sql, Tokens, Second, "SAVEPOINT")))
        {
            throw new NotSupportedException("AWS RDS Data API queries in SQL Workbay run as individual autocommitted statements.");
        }
        if (SqlStatementLocator.IsWord(Sql, Tokens, Start, "USE"))
        {
            throw new NotSupportedException("Choose the database when opening this AWS RDS Data API connection.");
        }
    }

    private static object? ReadValue(Field Value) => Value switch
    {
        { IsNull: true } => null,
        { StringValue: { } Text } => Text,
        { BooleanValue: { } Boolean } => Boolean,
        { LongValue: { } Integer } => Integer,
        { DoubleValue: { } Fraction } => Fraction,
        { BlobValue: { } Blob } => Blob.ToArray(),
        { ArrayValue: { } Array } => JsonSerializer.Serialize(ReadArray(Array), ArrayJson),
        _ => null
    };

    private static object ReadArray(ArrayValue Array) => Array switch
    {
        { StringValues: { } Values } => Values,
        { LongValues: { } Values } => Values,
        { DoubleValues: { } Values } => Values,
        { BooleanValues: { } Values } => Values,
        { ArrayValues: { } Values } => Values.Select(ReadArray).ToArray(),
        _ => System.Array.Empty<object>()
    };

    public ValueTask DisposeAsync()
    {
        Volatile.Write(ref Disposed, true);
        return ValueTask.CompletedTask;
    }
}
