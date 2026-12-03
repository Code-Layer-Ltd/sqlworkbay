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
    private readonly DbConnection Connection;
    private readonly string Database;
    private readonly SemaphoreSlim Gate = new(1, 1);
    private bool Disposed;

    private DriverSession(DbConnection ConnectionArgument, DriverAdapter Driver)
    {
        Connection = ConnectionArgument;
        Database = DriverCatalog.GetDatabase(ConnectionArgument);
        IdentifierQuoting = DriverCatalog.GetIdentifierQuoting(ConnectionArgument, Driver);
        ServerVersion = ReadServerVersion(ConnectionArgument);
    }

    public string ServerVersion { get; }
    public DriverIdentifierQuoting IdentifierQuoting { get; }
    public bool IsConnected => !Volatile.Read(ref Disposed) && (Connection.State & ConnectionState.Open) != 0;
    public string? CurrentDatabase => IsConnected ? Database : null;

    internal static Task<DriverSession> ConnectAsync(DriverAdapter Driver, string? Database, CancellationToken Token) =>
        Task.Run(() =>
        {
            var Connection = DriverConnections.Open(Driver, Token);
            try
            {
                var Session = new DriverSession(Connection, Driver);
                Session.ValidateDatabase(Database);
                Token.ThrowIfCancellationRequested();
                return Session;
            }
            catch
            {
                Connection.Dispose();
                throw;
            }
        }, Token);

    public Task ChangeDatabaseAsync(string Database, CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref Disposed), this);
        ValidateDatabase(Database);
        return Task.CompletedTask;
    }

    public async Task<QuerySummary> ExecuteAsync(string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int? DefaultSelectLimit = null)
    {
        await Gate.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref Disposed), this);
            // The default ADO.NET async implementations can run driver calls synchronously.
            return await Task.Run(() => ExecuteCoreAsync(Sql, Publish, Token, DefaultSelectLimit), Token)
                .ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Disposed)
            {
                Volatile.Write(ref Disposed, true);
                await Task.Run(Connection.Dispose).ConfigureAwait(false);
            }
        }
        finally
        {
            Gate.Release();
        }
    }

#pragma warning disable CA1849, RCS1261 // Synchronous driver calls run on a worker thread.
    private async Task<QuerySummary> ExecuteCoreAsync(string Sql, Func<QueryUpdate, ValueTask> Publish, CancellationToken Token,
        int? DefaultSelectLimit)
    {
        using var Command = Connection.CreateCommand();
        Command.CommandText = Sql;
        using var Cancellation = Token.UnsafeRegister(static (State, _) => TryCancel((DbCommand)State!), Command);
        Token.ThrowIfCancellationRequested();
        try
        {
            using var Reader = Command.ExecuteReader(CommandBehavior.SequentialAccess);
            long TotalRows = 0;
            long TotalRetained = 0;
            int Sets = 0;
            bool PreviewLimited = false;
            do
            {
                Token.ThrowIfCancellationRequested();
                int Columns = Math.Min(Reader.FieldCount, ColumnLimit);
                if (Columns == 0)
                {
                    continue;
                }

                var Names = Enumerable.Range(0, Columns).Select(Reader.GetName).ToArray();
                await PublishAsync(new ResultStarted(Names)).ConfigureAwait(false);
                var Batch = new List<ResultRow>(RowsPerBatch);
                long Bytes = 0;
                long Rows = 0;
                long Retained = 0;
                bool Shortened = Columns < Reader.FieldCount;
                long LastPublish = Stopwatch.GetTimestamp();

                while (Reader.Read())
                {
                    Token.ThrowIfCancellationRequested();
                    Rows++;
                    if (DefaultSelectLimit is > 0 && Retained >= DefaultSelectLimit.Value)
                    {
                        continue;
                    }

                    var Values = new string?[Columns];
                    bool[]? Truncated = null;
                    string?[]? FullValues = null;
                    for (int Column = 0; Column < Columns; Column++)
                    {
                        Values[Column] = FormatValue(Reader.GetValue(Column), out bool Partial, out string? Full);
                        if (Full is not null)
                        {
                            (FullValues ??= new string?[Columns])[Column] = Full;
                        }
                        if (Partial)
                        {
                            (Truncated ??= new bool[Columns])[Column] = true;
                            Shortened = true;
                        }
                    }
                    var Row = new ResultRow(Values, Truncated, FullValues);
                    Batch.Add(Row);
                    Bytes += Row.EstimatedBytes + Row.FullValueBytes;
                    Retained++;
                    if (Retained == 1 || Batch.Count == RowsPerBatch || Bytes >= BytesPerBatch ||
                        Stopwatch.GetElapsedTime(LastPublish).TotalMilliseconds >= 50)
                    {
                        await PublishAsync(new RowsReceived(Batch.ToArray())).ConfigureAwait(false);
                        Batch.Clear();
                        Bytes = 0;
                        LastPublish = Stopwatch.GetTimestamp();
                    }
                }

                if (Batch.Count > 0)
                {
                    await PublishAsync(new RowsReceived(Batch.ToArray())).ConfigureAwait(false);
                }
                await PublishAsync(new ResultFinished(Rows, Shortened, Retained < Rows ? Retained : null)).ConfigureAwait(false);
                TotalRows += Rows;
                TotalRetained += Retained;
                PreviewLimited |= Shortened;
                Sets++;
                Token.ThrowIfCancellationRequested();
            }
            while (Reader.NextResult());

            Token.ThrowIfCancellationRequested();
            int Affected = Reader.RecordsAffected;
            return new QuerySummary(TotalRows, Sets, Affected >= 0 ? Affected : null, PreviewLimited,
                TotalRetained < TotalRows ? TotalRetained : null);
        }
        catch (Exception Error) when (Token.IsCancellationRequested && Error is DbException or InvalidOperationException)
        {
            throw new OperationCanceledException("Query cancelled.", Error, Token);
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

#pragma warning restore CA1849, RCS1261

    private void ValidateDatabase(string? TargetDatabase)
    {
        if (!string.IsNullOrEmpty(TargetDatabase) && !string.Equals(TargetDatabase, Database, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Choose the database in the driver connection string.");
        }
    }

    private static string ReadServerVersion(DbConnection Connection)
    {
        try
        {
            return Connection.ServerVersion;
        }
        catch (Exception Error) when (Error is DbException or InvalidOperationException or NotSupportedException)
        {
            return "";
        }
    }

    private static void TryCancel(DbCommand Command)
    {
        try
        {
            Command.Cancel();
        }
        catch (Exception Error) when (Error is DbException or InvalidOperationException or NotSupportedException)
        {
            // Some drivers cannot cancel an in-flight call. The token is checked when that call returns.
        }
    }

    private static string? FormatValue(object Value, out bool Shortened, out string? Full)
    {
        Shortened = false;
        Full = null;
        if (Value is DBNull)
        {
            return null;
        }
        if (Value is byte[] Bytes)
        {
            Shortened = Bytes.Length > BinaryLimit;
            return "0x" + Convert.ToHexString(Bytes.AsSpan(0, Math.Min(Bytes.Length, BinaryLimit))) + (Shortened ? "…" : "");
        }

        string Text = Value switch
        {
            DateTime Date => Date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            DateTimeOffset Date => Date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture),
            IFormattable Formatted => Formatted.ToString(null, CultureInfo.InvariantCulture),
            _ => Value.ToString() ?? ""
        };
        Shortened = Text.Length > TextLimit;
        if (Shortened && Text.Length <= StructuredResultValue.MaxCharacters && StructuredResultValue.LooksStructured(Text))
        {
            Full = Text;
        }
        return Shortened ? Text[..(char.IsHighSurrogate(Text[TextLimit - 1]) ? TextLimit - 1 : TextLimit)] + "…" : Text;
    }
}
