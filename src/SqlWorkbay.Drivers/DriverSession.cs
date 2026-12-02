using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.Drivers;

public sealed class DriverSession : IDatabaseSession
{
    private const int ColumnLimit = 256;
    private const int TextLimit = 2_048;
    private const int BinaryLimit = 128;
    private const int RowsPerBatch = 64;
    private const int BytesPerBatch = 2 * 1024 * 1024;
    private readonly DbConnection _connection;
    private readonly string _database;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    private DriverSession(DbConnection connection)
    {
        _connection = connection;
        _database = DriverCatalog.GetDatabase(connection);
        IdentifierQuoting = DriverCatalog.GetIdentifierQuoting(connection);
        ServerVersion = ReadServerVersion(connection);
    }

    public string ServerVersion { get; }
    public DriverIdentifierQuoting IdentifierQuoting { get; }
    public bool IsConnected => !Volatile.Read(ref _disposed) && (_connection.State & ConnectionState.Open) != 0;
    public string? CurrentDatabase => IsConnected ? _database : null;

    public static Task<DriverSession> ConnectAsync(Func<DbConnection> create, string? database, CancellationToken token) =>
        Task.Run(() =>
        {
            var connection = DriverConnections.Open(create, token);
            try
            {
                var session = new DriverSession(connection);
                session.ValidateDatabase(database);
                token.ThrowIfCancellationRequested();
                return session;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }, token);

    public Task ChangeDatabaseAsync(string database, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        ValidateDatabase(database);
        return Task.CompletedTask;
    }

    public async Task<QuerySummary> ExecuteAsync(string sql, Func<QueryUpdate, ValueTask> publish,
        CancellationToken cancellationToken, int? defaultSelectLimit = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
            // ODBC and OLE DB driver calls are synchronous, including the default ADO.NET async implementations.
            return await Task.Run(() => ExecuteCoreAsync(sql, publish, cancellationToken, defaultSelectLimit), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_disposed)
            {
                Volatile.Write(ref _disposed, true);
                await Task.Run(_connection.Dispose).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<QuerySummary> ExecuteCoreAsync(string sql, Func<QueryUpdate, ValueTask> publish, CancellationToken token,
        int? defaultSelectLimit)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        using var cancellation = token.UnsafeRegister(static (state, _) => TryCancel((DbCommand)state!), command);
        token.ThrowIfCancellationRequested();
        try
        {
            using var reader = command.ExecuteReader(CommandBehavior.SequentialAccess);
            long totalRows = 0;
            long totalRetained = 0;
            int sets = 0;
            bool previewLimited = false;
            do
            {
                token.ThrowIfCancellationRequested();
                int columns = Math.Min(reader.FieldCount, ColumnLimit);
                if (columns == 0)
                {
                    continue;
                }

                var names = Enumerable.Range(0, columns).Select(reader.GetName).ToArray();
                await PublishAsync(new ResultStarted(names)).ConfigureAwait(false);
                var batch = new List<ResultRow>(RowsPerBatch);
                int bytes = 0;
                long rows = 0;
                long retained = 0;
                bool shortened = columns < reader.FieldCount;
                long lastPublish = Stopwatch.GetTimestamp();

                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    rows++;
                    if (defaultSelectLimit is > 0 && retained >= defaultSelectLimit.Value)
                    {
                        continue;
                    }

                    var values = new string?[columns];
                    bool[]? truncated = null;
                    for (int column = 0; column < columns; column++)
                    {
                        values[column] = FormatValue(reader.GetValue(column), out bool partial);
                        if (partial)
                        {
                            (truncated ??= new bool[columns])[column] = true;
                            shortened = true;
                        }
                    }
                    var row = new ResultRow(values, truncated);
                    batch.Add(row);
                    bytes += row.EstimatedBytes;
                    retained++;
                    if (retained == 1 || batch.Count == RowsPerBatch || bytes >= BytesPerBatch ||
                        Stopwatch.GetElapsedTime(lastPublish).TotalMilliseconds >= 50)
                    {
                        await PublishAsync(new RowsReceived(batch.ToArray())).ConfigureAwait(false);
                        batch.Clear();
                        bytes = 0;
                        lastPublish = Stopwatch.GetTimestamp();
                    }
                }

                if (batch.Count > 0)
                {
                    await PublishAsync(new RowsReceived(batch.ToArray())).ConfigureAwait(false);
                }
                await PublishAsync(new ResultFinished(rows, shortened, retained < rows ? retained : null)).ConfigureAwait(false);
                totalRows += rows;
                totalRetained += retained;
                previewLimited |= shortened;
                sets++;
                token.ThrowIfCancellationRequested();
            }
            while (reader.NextResult());

            token.ThrowIfCancellationRequested();
            int affected = reader.RecordsAffected;
            return new QuerySummary(totalRows, sets, affected >= 0 ? affected : null, previewLimited,
                totalRetained < totalRows ? totalRetained : null);
        }
        catch (Exception exception) when (token.IsCancellationRequested && exception is DbException or InvalidOperationException)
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

    private void ValidateDatabase(string? database)
    {
        if (!string.IsNullOrEmpty(database) && !string.Equals(database, _database, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Choose the database in the driver connection string.");
        }
    }

    private static string ReadServerVersion(DbConnection connection)
    {
        try
        {
            return connection.ServerVersion;
        }
        catch (Exception exception) when (exception is DbException or InvalidOperationException or NotSupportedException)
        {
            return "";
        }
    }

    private static void TryCancel(DbCommand command)
    {
        try
        {
            command.Cancel();
        }
        catch (Exception exception) when (exception is DbException or InvalidOperationException or NotSupportedException)
        {
            // Some drivers cannot cancel an in-flight call. The token is checked when that call returns.
        }
    }

    private static string? FormatValue(object value, out bool shortened)
    {
        shortened = false;
        if (value is DBNull)
        {
            return null;
        }
        if (value is byte[] bytes)
        {
            shortened = bytes.Length > BinaryLimit;
            return "0x" + Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, BinaryLimit))) + (shortened ? "…" : "");
        }

        string text = value switch
        {
            DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            DateTimeOffset date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture),
            IFormattable formatted => formatted.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? ""
        };
        shortened = text.Length > TextLimit;
        return shortened ? text[..(char.IsHighSurrogate(text[TextLimit - 1]) ? TextLimit - 1 : TextLimit)] + "…" : text;
    }
}
