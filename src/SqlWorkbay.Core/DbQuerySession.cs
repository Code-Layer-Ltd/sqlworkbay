using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;

namespace SqlWorkbay.Core;

public sealed class DbQuerySession(
    DbConnection Connection, string TargetDatabase, Func<CancellationToken, Task<TransactionState>> ReadTransactionState,
    string? ServerVersionArgument = null, bool UseAsync = false, DbConnection? TransactionObserver = null,
    Action<DbCommand>? CancelCommand = null,
    Func<string, CancellationToken, IEnumerable<SqlTextSpan>>? SplitStatements = null,
    Func<string, bool>? RollsBack = null,
    Func<DbException, string, SqlTextSpan?>? LocateSyntaxError = null) : ITransactionSession
{
    internal const int ColumnLimit = 256;
    private const int TextLimit = 2_048;
    private const int BinaryLimit = 128;
    internal const int RowsPerBatch = 64;
    private const int BytesPerBatch = 2 * 1024 * 1024;
    private readonly SemaphoreSlim Gate = new(1, 1);
    private readonly string Database = TargetDatabase;
    private bool Disposed;

    public string ServerVersion { get; } = ServerVersionArgument ?? Connection.ServerVersion;
    public string? CurrentDatabase => IsConnected ? Database : null;
    public bool IsConnected => !Volatile.Read(ref Disposed) && (Connection.State & ConnectionState.Open) != 0;

    public Task ChangeDatabaseAsync(string TargetDatabase, CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref Disposed), this);
        if (!string.Equals(TargetDatabase, Database, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Choose the database when opening this connection.");
        }
        return Task.CompletedTask;
    }

    public Task<QuerySummary> ExecuteAsync(string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int? DefaultSelectLimit = null) =>
        ExecuteAsync(Sql, Publish, Token, DefaultSelectLimit, ValueStore: null);

    public async Task<QuerySummary> ExecuteAsync(string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int? DefaultSelectLimit, StructuredValueStore? ValueStore)
    {
        await Gate.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            return UseAsync
                ? await ExecuteStatementsAsync(Sql, Publish, Token, DefaultSelectLimit, ValueStore).ConfigureAwait(false)
                : await Task.Run(() => ExecuteStatementsAsync(Sql, Publish, Token, DefaultSelectLimit, ValueStore), Token)
                    .ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<TransactionState> ReadTransactionStateAsync(CancellationToken Token)
    {
        await Gate.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            return await ReadTransactionState(Token).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    public Task EndTransactionAsync(bool Commit, CancellationToken Token) =>
        ExecuteAsync(Commit ? "COMMIT;" : "ROLLBACK;", _ => ValueTask.CompletedTask, Token);

    public async ValueTask DisposeAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Disposed)
            {
                return;
            }
            Volatile.Write(ref Disposed, true);
            try
            {
                if (UseAsync)
                {
                    await Connection.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    await Task.Run(Connection.Dispose).ConfigureAwait(false);
                }
            }
            finally
            {
                if (TransactionObserver is not null)
                {
                    await TransactionObserver.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<QuerySummary> ExecuteStatementsAsync(string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int? DefaultSelectLimit, StructuredValueStore? ValueStore)
    {
        long Rows = 0;
        long Retained = 0;
        long? Affected = null;
        int Sets = 0;
        bool Shortened = false;
        int FirstTransactionResult = 0;
        bool TransactionOpen = RollsBack is not null &&
            await ReadTransactionState(Token).ConfigureAwait(false) == TransactionState.Open;
        var Buffer = new CellBuffer(ValueStore);
        foreach (var Range in SplitStatements?.Invoke(Sql, Token) ?? [new SqlTextSpan(0, Sql.Length)])
        {
            Token.ThrowIfCancellationRequested();
            string Statement = Sql[Range.Start..Range.End];
            var Result = await ExecuteCommandAsync(Statement, Range.Start, Publish, Token, DefaultSelectLimit, Buffer).ConfigureAwait(false);
            Rows += Result.RowsRead;
            Retained += Result.RowsRetained ?? Result.RowsRead;
            if (Result.RowsAffected is long Changed)
            {
                Affected = (Affected ?? 0) + Changed;
            }
            Sets += Result.ResultSetCount;
            Shortened |= Result.PreviewLimited;
            if (RollsBack is not null)
            {
                if (Sets > FirstTransactionResult && RollsBack(Statement))
                {
                    await Publish(new ResultsRolledBack(FirstTransactionResult)).ConfigureAwait(false);
                }
                bool StillOpen = await ReadTransactionState(Token).ConfigureAwait(false) == TransactionState.Open;
                if (!TransactionOpen || !StillOpen)
                {
                    FirstTransactionResult = Sets;
                }
                TransactionOpen = StillOpen;
            }
        }
        return new QuerySummary(Rows, Sets, Affected, Shortened, Retained < Rows ? Retained : null);
    }

    private async Task<QuerySummary> ExecuteCommandAsync(string Sql, int SourceStart, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int? DefaultSelectLimit, CellBuffer Buffer)
    {
        await using var Command = Connection.CreateCommand();
        Command.CommandText = Sql;
        await using var Cancellation = UseAsync ? default : Token.UnsafeRegister(_ => TryCancel(Command), null);
        Token.ThrowIfCancellationRequested();
        try
        {
#pragma warning disable CA1849 // The synchronous provider path runs on a worker thread.
            await using var Reader = UseAsync
                ? await Command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, Token).ConfigureAwait(false)
                : Command.ExecuteReader(CommandBehavior.SequentialAccess);
#pragma warning restore CA1849
            try
            {
                long TotalRows = 0;
                long TotalRetained = 0;
                int Sets = 0;
                bool Shortened = false;
                do
                {
                    Token.ThrowIfCancellationRequested();
                    if (Reader.FieldCount > 0)
                    {
                        var Result = await PublishResultAsync(Reader, PublishAsync, Buffer, DefaultSelectLimit, Token).ConfigureAwait(false);
                        TotalRows += Result.RowsRead;
                        TotalRetained += Result.RowsRetained ?? Result.RowsRead;
                        Shortened |= Result.PreviewLimited;
                        Sets++;
                    }
                    Token.ThrowIfCancellationRequested();
                }
#pragma warning disable CA1849 // The synchronous provider path runs on a worker thread.
                while (UseAsync ? await Reader.NextResultAsync(Token).ConfigureAwait(false) : Reader.NextResult());
#pragma warning restore CA1849

                Token.ThrowIfCancellationRequested();
                int Affected = Reader.RecordsAffected;
                return new QuerySummary(TotalRows, Sets, Affected >= 0 ? Affected : null, Shortened,
                    TotalRetained < TotalRows ? TotalRetained : null);
            }
            catch (OperationCanceledException) when (UseAsync && Token.IsCancellationRequested)
            {
                // Cancellation between reads must also notify the server before disposing the reader.
                TryCancel(Command);
                throw;
            }
        }
        catch (DbException Exception) when (Token.IsCancellationRequested)
        {
            throw new OperationCanceledException("Query cancelled.", Exception, Token);
        }
        catch (DbException Exception) when (LocateSyntaxError is not null)
        {
            if (LocateSyntaxError(Exception, Sql) is { } Range)
            {
                await Publish(new QuerySyntaxError(new SqlTextSpan(SourceStart + Range.Start, Range.Length), Exception.Message)).ConfigureAwait(false);
            }
            throw;
        }

        async ValueTask PublishAsync(QueryUpdate Update)
        {
            Token.ThrowIfCancellationRequested();
            try
            {
                await Publish(Update).ConfigureAwait(false);
            }
            catch
            {
                TryCancel(Command);
                throw;
            }
        }
    }

    private async Task<ResultFinished> PublishResultAsync(DbDataReader Reader, Func<QueryUpdate, ValueTask> Publish,
        CellBuffer Buffer, int? DefaultSelectLimit, CancellationToken Token)
    {
        int Columns = Math.Min(Reader.FieldCount, ColumnLimit);
        var Names = Enumerable.Range(0, Columns).Select(Reader.GetName).ToArray();
        await Publish(new ResultStarted(Names)).ConfigureAwait(false);

        var Batch = new List<ResultRow>(RowsPerBatch);
        long BatchBytes = 0;
        long Rows = 0;
        long Retained = 0;
        bool Shortened = Columns < Reader.FieldCount;
        long LastPublish = Stopwatch.GetTimestamp();
        while (true)
        {
            Token.ThrowIfCancellationRequested();
#pragma warning disable CA1849 // The synchronous provider path runs on a worker thread.
            if (!(UseAsync ? await Reader.ReadAsync(Token).ConfigureAwait(false) : Reader.Read()))
#pragma warning restore CA1849
            {
                break;
            }
            Rows++;
            if (DefaultSelectLimit is > 0 && Retained >= DefaultSelectLimit.Value)
            {
                continue;
            }

            var Values = new string?[Columns];
            bool[]? Truncated = null;
            string?[]? FullValues = null;
            StoredStructuredValue?[]? StoredValues = null;
            for (int Column = 0; Column < Columns; Column++)
            {
                Token.ThrowIfCancellationRequested();
                var Cell = UseAsync
                    ? await ReadCellAsync(Reader, Column, Buffer, Token).ConfigureAwait(false)
                    : FormatValue(Reader.GetValue(Column));
                Values[Column] = Cell.Text;
                if (Cell.Full is not null)
                {
                    (FullValues ??= new string?[Columns])[Column] = Cell.Full;
                }
                if (Cell.Stored is not null)
                {
                    (StoredValues ??= new StoredStructuredValue?[Columns])[Column] = Cell.Stored;
                }
                if (Cell.Truncated)
                {
                    (Truncated ??= new bool[Columns])[Column] = true;
                    Shortened = true;
                }
            }

            var Row = new ResultRow(Values, Truncated, FullValues, StoredValues);
            Batch.Add(Row);
            BatchBytes += Row.EstimatedBytes + Row.FullValueBytes;
            Retained++;
            if (Retained == 1 || Batch.Count == RowsPerBatch || BatchBytes >= BytesPerBatch ||
                Stopwatch.GetElapsedTime(LastPublish).TotalMilliseconds >= 50)
            {
                await Publish(new RowsReceived(Batch.ToArray())).ConfigureAwait(false);
                Batch.Clear();
                BatchBytes = 0;
                LastPublish = Stopwatch.GetTimestamp();
            }
        }
        if (Batch.Count > 0)
        {
            await Publish(new RowsReceived(Batch.ToArray())).ConfigureAwait(false);
        }

        var Finished = new ResultFinished(Rows, Shortened, Retained < Rows ? Retained : null);
        await Publish(Finished).ConfigureAwait(false);
        return Finished;
    }

    private static async ValueTask<Cell> ReadCellAsync(DbDataReader Reader, int Ordinal, CellBuffer Buffer,
        CancellationToken Token)
    {
        if (await Reader.IsDBNullAsync(Ordinal, Token).ConfigureAwait(false))
        {
            return default;
        }
        var FieldType = Reader.GetFieldType(Ordinal);
        if (FieldType == typeof(byte[]))
        {
            await using var StreamValue = await Reader.GetFieldValueAsync<Stream>(Ordinal, Token).ConfigureAwait(false);
            int Length = await StreamValue.ReadAtLeastAsync(Buffer.Binary, Buffer.Binary.Length, throwOnEndOfStream: false, Token)
                .ConfigureAwait(false);
            return FormatBinary(Buffer.Binary.AsSpan(0, Length));
        }
        if (FieldType == typeof(string))
        {
            TextReader Text;
            try
            {
                Text = await Reader.GetFieldValueAsync<TextReader>(Ordinal, Token).ConfigureAwait(false);
            }
            catch (InvalidCastException)
            {
                // A custom provider type can map to string without a streaming converter.
                return FormatText(await Reader.GetFieldValueAsync<string>(Ordinal, Token).ConfigureAwait(false));
            }
            using (Text)
            {
                int Length = await Text.ReadBlockAsync(Buffer.Text, Token).ConfigureAwait(false);
                var Preview = FormatText(Buffer.Text.AsSpan(0, Length));
                if (Length > TextLimit && (StructuredResultValue.LooksStructured(Buffer.Text.AsSpan(0, Length)) ||
                    Reader.GetDataTypeName(Ordinal) is "json" or "jsonb" or "xml"))
                {
                    var (Full, Stored) = await StructuredValueWriter.ReadAsync(Text, Buffer.Text.AsMemory(0, Length),
                        Buffer.ValueStore, Token).ConfigureAwait(false);
                    return Preview with { Full = Full, Stored = Stored };
                }
                return Preview;
            }
        }
        return FormatValue(await Reader.GetFieldValueAsync<object>(Ordinal, Token).ConfigureAwait(false));
    }

    private void TryCancel(DbCommand Command)
    {
        try
        {
            if (CancelCommand is null)
            {
                Command.Cancel();
            }
            else
            {
                CancelCommand(Command);
            }
        }
        catch (Exception Error) when (Error is DbException or InvalidOperationException or NotSupportedException)
        {
            // A cancellation request can race reader or command cleanup.
        }
    }

    internal static Cell FormatValue(object? Value) => Value switch
    {
        null or DBNull => default,
        byte[] Binary => FormatBinary(Binary),
        DateTime Date when Date.Kind == DateTimeKind.Utc => new(Date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture)),
        DateTime Date => new(Date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)),
        DateTimeOffset Date => new(Date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture)),
        DateOnly Date => new(Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        TimeOnly Time => new(Time.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)),
        IFormattable Formatted => FormatText(Formatted.ToString(null, CultureInfo.InvariantCulture)),
        _ => FormatText(Value.ToString())
    };

    private static Cell FormatText(string? Text) => FormatText(Text.AsSpan()) with
    {
        Full = Text is { Length: > TextLimit and <= StructuredResultValue.MaxCharacters } &&
            StructuredResultValue.LooksStructured(Text) ? Text : null
    };

    private static Cell FormatText(ReadOnlySpan<char> Text)
    {
        if (Text.Length <= TextLimit)
        {
            return new(Text.ToString());
        }

        int Length = char.IsHighSurrogate(Text[TextLimit - 1]) ? TextLimit - 1 : TextLimit;
        return new(string.Concat(Text[..Length], "…"), true);
    }

    private static Cell FormatBinary(ReadOnlySpan<byte> Binary)
    {
        bool Shortened = Binary.Length > BinaryLimit;
        return new("0x" + Convert.ToHexString(Binary[..Math.Min(Binary.Length, BinaryLimit)]) + (Shortened ? "…" : ""), Shortened);
    }

    internal readonly record struct Cell(string? Text, bool Truncated = false, string? Full = null, StoredStructuredValue? Stored = null);

    private sealed class CellBuffer(StructuredValueStore? Store)
    {
        public byte[] Binary { get; } = new byte[BinaryLimit + 1];
        public char[] Text { get; } = new char[TextLimit + 1];
        public StructuredValueStore? ValueStore { get; } = Store;
    }
}
