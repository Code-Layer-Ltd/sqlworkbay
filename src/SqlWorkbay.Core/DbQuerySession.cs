using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;

namespace SqlWorkbay.Core;

public sealed class DbQuerySession(
    DbConnection connection, string database, Func<CancellationToken, Task<TransactionState>> readTransactionState,
    string? serverVersion = null, bool useAsync = false, DbConnection? transactionObserver = null,
    Action<DbCommand>? cancelCommand = null,
    Func<string, CancellationToken, IEnumerable<string>>? splitStatements = null) : ITransactionSession
{
    private const int ColumnLimit = 256;
    private const int TextLimit = 2_048;
    private const int BinaryLimit = 128;
    private const int RowsPerBatch = 64;
    private const int BytesPerBatch = 2 * 1024 * 1024;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _database = database;
    private bool _disposed;

    public string ServerVersion { get; } = serverVersion ?? connection.ServerVersion;
    public string? CurrentDatabase => IsConnected ? _database : null;
    public bool IsConnected => !Volatile.Read(ref _disposed) && (connection.State & ConnectionState.Open) != 0;

    public Task ChangeDatabaseAsync(string database, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        if (!string.Equals(database, _database, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Choose the database when opening this connection.");
        }
        return Task.CompletedTask;
    }

    public async Task<QuerySummary> ExecuteAsync(string sql, Func<QueryUpdate, ValueTask> publish,
        CancellationToken cancellationToken, int? defaultSelectLimit = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return useAsync
                ? await ExecuteStatementsAsync(sql, publish, cancellationToken, defaultSelectLimit).ConfigureAwait(false)
                : await Task.Run(() => ExecuteStatementsAsync(sql, publish, cancellationToken, defaultSelectLimit), cancellationToken)
                    .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TransactionState> ReadTransactionStateAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await readTransactionState(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task EndTransactionAsync(bool commit, CancellationToken cancellationToken) =>
        ExecuteAsync(commit ? "COMMIT;" : "ROLLBACK;", _ => ValueTask.CompletedTask, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }
            Volatile.Write(ref _disposed, true);
            try
            {
                if (useAsync)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    await Task.Run(connection.Dispose).ConfigureAwait(false);
                }
            }
            finally
            {
                if (transactionObserver is not null)
                {
                    await transactionObserver.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<QuerySummary> ExecuteStatementsAsync(string sql, Func<QueryUpdate, ValueTask> publish,
        CancellationToken token, int? defaultSelectLimit)
    {
        long rows = 0;
        long retained = 0;
        long? affected = null;
        int sets = 0;
        bool shortened = false;
        var buffer = new CellBuffer();
        foreach (string statement in splitStatements?.Invoke(sql, token) ?? [sql])
        {
            token.ThrowIfCancellationRequested();
            var result = await ExecuteCommandAsync(statement, publish, token, defaultSelectLimit, buffer).ConfigureAwait(false);
            rows += result.RowsRead;
            retained += result.RowsRetained ?? result.RowsRead;
            if (result.RowsAffected is long changed)
            {
                affected = (affected ?? 0) + changed;
            }
            sets += result.ResultSetCount;
            shortened |= result.PreviewLimited;
        }
        return new QuerySummary(rows, sets, affected, shortened, retained < rows ? retained : null);
    }

    private async Task<QuerySummary> ExecuteCommandAsync(string sql, Func<QueryUpdate, ValueTask> publish, CancellationToken token,
        int? defaultSelectLimit, CellBuffer buffer)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var cancellation = useAsync ? default : token.UnsafeRegister(_ => TryCancel(command), null);
        token.ThrowIfCancellationRequested();
        try
        {
            await using var reader = useAsync
                ? await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token).ConfigureAwait(false)
                : command.ExecuteReader(CommandBehavior.SequentialAccess);
            try
            {
                long totalRows = 0;
                long totalRetained = 0;
                int sets = 0;
                bool shortened = false;
                do
                {
                    token.ThrowIfCancellationRequested();
                    if (reader.FieldCount > 0)
                    {
                        var result = await PublishResultAsync(reader, PublishAsync, buffer, defaultSelectLimit, token).ConfigureAwait(false);
                        totalRows += result.RowsRead;
                        totalRetained += result.RowsRetained ?? result.RowsRead;
                        shortened |= result.PreviewLimited;
                        sets++;
                    }
                    token.ThrowIfCancellationRequested();
                }
                while (useAsync ? await reader.NextResultAsync(token).ConfigureAwait(false) : reader.NextResult());

                token.ThrowIfCancellationRequested();
                int affected = reader.RecordsAffected;
                return new QuerySummary(totalRows, sets, affected >= 0 ? affected : null, shortened,
                    totalRetained < totalRows ? totalRetained : null);
            }
            catch (OperationCanceledException) when (useAsync && token.IsCancellationRequested)
            {
                // Cancellation between reads must also notify the server before disposing the reader.
                TryCancel(command);
                throw;
            }
        }
        catch (DbException exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException("Query cancelled.", exception, token);
        }

        async ValueTask PublishAsync(QueryUpdate update)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await publish(update).ConfigureAwait(false);
            }
            catch
            {
                TryCancel(command);
                throw;
            }
        }
    }

    private async Task<ResultFinished> PublishResultAsync(DbDataReader reader, Func<QueryUpdate, ValueTask> publish,
        CellBuffer buffer, int? defaultSelectLimit, CancellationToken token)
    {
        int columns = Math.Min(reader.FieldCount, ColumnLimit);
        var names = Enumerable.Range(0, columns).Select(reader.GetName).ToArray();
        await publish(new ResultStarted(names)).ConfigureAwait(false);

        var batch = new List<ResultRow>(RowsPerBatch);
        int batchBytes = 0;
        long rows = 0;
        long retained = 0;
        bool shortened = columns < reader.FieldCount;
        long lastPublish = Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!(useAsync ? await reader.ReadAsync(token).ConfigureAwait(false) : reader.Read()))
            {
                break;
            }
            rows++;
            if (defaultSelectLimit is > 0 && retained >= defaultSelectLimit.Value)
            {
                continue;
            }

            var values = new string?[columns];
            bool[]? truncated = null;
            for (int column = 0; column < columns; column++)
            {
                token.ThrowIfCancellationRequested();
                var cell = useAsync
                    ? await ReadCellAsync(reader, column, buffer, token).ConfigureAwait(false)
                    : FormatValue(reader.GetValue(column));
                values[column] = cell.Text;
                if (cell.Truncated)
                {
                    (truncated ??= new bool[columns])[column] = true;
                    shortened = true;
                }
            }

            var row = new ResultRow(values, truncated);
            batch.Add(row);
            batchBytes += row.EstimatedBytes;
            retained++;
            if (retained == 1 || batch.Count == RowsPerBatch || batchBytes >= BytesPerBatch ||
                Stopwatch.GetElapsedTime(lastPublish).TotalMilliseconds >= 50)
            {
                await publish(new RowsReceived(batch.ToArray())).ConfigureAwait(false);
                batch.Clear();
                batchBytes = 0;
                lastPublish = Stopwatch.GetTimestamp();
            }
        }
        if (batch.Count > 0)
        {
            await publish(new RowsReceived(batch.ToArray())).ConfigureAwait(false);
        }

        var finished = new ResultFinished(rows, shortened, retained < rows ? retained : null);
        await publish(finished).ConfigureAwait(false);
        return finished;
    }

    private static async ValueTask<Cell> ReadCellAsync(DbDataReader reader, int ordinal, CellBuffer buffer,
        CancellationToken token)
    {
        if (await reader.IsDBNullAsync(ordinal, token).ConfigureAwait(false))
        {
            return default;
        }
        var fieldType = reader.GetFieldType(ordinal);
        if (fieldType == typeof(byte[]))
        {
            await using var stream = await reader.GetFieldValueAsync<Stream>(ordinal, token).ConfigureAwait(false);
            int length = await stream.ReadAtLeastAsync(buffer.Binary, buffer.Binary.Length, throwOnEndOfStream: false, token)
                .ConfigureAwait(false);
            return FormatBinary(buffer.Binary.AsSpan(0, length));
        }
        if (fieldType == typeof(string))
        {
            TextReader text;
            try
            {
                text = await reader.GetFieldValueAsync<TextReader>(ordinal, token).ConfigureAwait(false);
            }
            catch (InvalidCastException)
            {
                // A custom provider type can map to string without a streaming converter.
                return FormatText(await reader.GetFieldValueAsync<string>(ordinal, token).ConfigureAwait(false));
            }
            using (text)
            {
                int length = await text.ReadBlockAsync(buffer.Text, token).ConfigureAwait(false);
                return FormatText(buffer.Text.AsSpan(0, length));
            }
        }
        return FormatValue(await reader.GetFieldValueAsync<object>(ordinal, token).ConfigureAwait(false));
    }

    private void TryCancel(DbCommand command)
    {
        try
        {
            if (cancelCommand is null)
            {
                command.Cancel();
            }
            else
            {
                cancelCommand(command);
            }
        }
        catch (Exception exception) when (exception is DbException or InvalidOperationException or NotSupportedException)
        {
            // A cancellation request can race reader or command cleanup.
        }
    }

    private static Cell FormatValue(object? value) => value switch
    {
        null or DBNull => default,
        byte[] binary => FormatBinary(binary),
        DateTime date when date.Kind == DateTimeKind.Utc => new(date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture)),
        DateTime date => new(date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)),
        DateTimeOffset date => new(date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture)),
        DateOnly date => new(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        TimeOnly time => new(time.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)),
        IFormattable formatted => FormatText(formatted.ToString(null, CultureInfo.InvariantCulture)),
        _ => FormatText(value.ToString())
    };

    private static Cell FormatText(ReadOnlySpan<char> text)
    {
        if (text.Length <= TextLimit)
        {
            return new(text.ToString());
        }

        int length = char.IsHighSurrogate(text[TextLimit - 1]) ? TextLimit - 1 : TextLimit;
        return new(string.Concat(text[..length], "…"), true);
    }

    private static Cell FormatBinary(ReadOnlySpan<byte> binary)
    {
        bool shortened = binary.Length > BinaryLimit;
        return new("0x" + Convert.ToHexString(binary[..Math.Min(binary.Length, BinaryLimit)]) + (shortened ? "…" : ""), shortened);
    }

    private readonly record struct Cell(string? Text, bool Truncated = false);

    private sealed class CellBuffer
    {
        public byte[] Binary { get; } = new byte[BinaryLimit + 1];
        public char[] Text { get; } = new char[TextLimit + 1];
    }
}
