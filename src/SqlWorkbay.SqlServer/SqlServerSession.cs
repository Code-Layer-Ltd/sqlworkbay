using System.Data;
using System.Data.SqlTypes;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerSession : IDatabaseSession
{
    private const int ColumnLimit = 256;
    private const int TextLimit = 2048;
    private const int BinaryLimit = 128;
    private readonly SqlConnection _connection;
    private bool _usable = true;

    private SqlServerSession(SqlConnection connection)
    {
        _connection = connection;
        ServerVersion = connection.ServerVersion;
    }

    public string ServerVersion { get; }
    public string? CurrentDatabase => IsConnected ? _connection.Database : null;
    public bool IsConnected => _usable && _connection.State == ConnectionState.Open;

    public static async Task<SqlServerSession> ConnectAsync(
        SqlServerConnectionOptions options, string? database, CancellationToken cancellationToken)
    {
        string requestedDatabase = database ?? options.Database;
        var connection = CreateConnection(options, database);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return new SqlServerSession(connection);
        }
        catch (SqlException exception) when (requestedDatabase.Length > 0 &&
            exception.Errors.Cast<SqlError>().Any(error => error.Number == 4060))
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException(
                $"SQL Server at {options.Host} couldn't open database \"{requestedDatabase}\" for this account. " +
                "Check the instance and database name, or clear Database to connect to the account's default database.",
                exception);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal const string ApplicationName = "SQL Workbay";

    internal static SqlConnection CreateConnection(SqlServerConnectionOptions options, string? database, string applicationName = ApplicationName)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = options.Port is { } port ? $"tcp:{options.Host},{port}" : options.Host,
            InitialCatalog = database ?? options.Database,
            IntegratedSecurity = options.IntegratedSecurity,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = options.TrustServerCertificate,
            HostNameInCertificate = options.TrustServerCertificate ? "" : options.CertificateHostName,
            ApplicationName = applicationName,
            PersistSecurityInfo = false,
            // SqlClient 8 enables TCP-only failover by default for remote hosts.
            MultiSubnetFailover = false,
            ConnectTimeout = 8,
            ConnectRetryCount = 0,
            Pooling = false
        };
        if (!options.IntegratedSecurity)
        {
            builder.UserID = options.User;
            builder.Password = options.Password;
        }

        return new SqlConnection(builder.ConnectionString);
    }

    public Task ChangeDatabaseAsync(string database, CancellationToken cancellationToken) =>
        _connection.ChangeDatabaseAsync(database, cancellationToken);

    public Task<QuerySummary> ExecuteAsync(string sql, Func<QueryUpdate, ValueTask> publish,
        CancellationToken cancellationToken, int? defaultSelectLimit = null) =>
        ExecuteScriptAsync(sql, publish, cancellationToken, defaultSelectLimit, firstLine: 1);

    public async Task<QuerySummary> ExecuteScriptAsync(string sql, Func<QueryUpdate, ValueTask> publish,
        CancellationToken cancellationToken, int? defaultSelectLimit, int firstLine) =>
        await ExecuteBatchesAsync(SqlServerLanguage.SplitBatches(sql, firstLine), publish, cancellationToken, defaultSelectLimit, capture: null)
            .ConfigureAwait(false);

    private async Task<QuerySummary> ExecuteBatchesAsync(IReadOnlyList<SqlServerBatch> batches, Func<QueryUpdate, ValueTask> publish,
        CancellationToken cancellationToken, int? defaultSelectLimit, ActualPlanCapture? capture)
    {
        long totalRows = 0, retainedRows = 0, affectedRows = 0;
        int resultSets = 0;
        bool anyAffected = false, previewLimited = false;
        var messages = new ConcurrentQueue<QueryMessage>();
        var destination = publish;
        SqlCommand? activeCommand = null;
        publish = async update =>
        {
            try
            {
                await destination(update).ConfigureAwait(false);
            }
            catch
            {
                activeCommand?.Cancel();
                throw;
            }
        };
        _connection.InfoMessage += OnInfo;
        try
        {
            foreach (var batch in batches)
            {
                var select = SqlServerLanguage.SimpleSelect(batch.Text);
                int? limit = select is { TopRowFilter: null } && select.OffsetClause?.FetchExpression is null
                    ? defaultSelectLimit : null;
                for (int repeat = 0; repeat < batch.Repeat; repeat++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var source = SqlServerProjection.TryCreate(select, CurrentDatabase);
                    using var command = new SqlCommand(batch.Text, _connection);
                    activeCommand = command;
                    try
                    {
                        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
                            .ConfigureAwait(false);
                        do
                        {
                            await PublishMessagesAsync().ConfigureAwait(false);
                            if (reader.FieldCount == 0)
                            {
                                continue;
                            }

                            ResultRow? firstRow = null;
                            if (capture is not null && ActualPlanCapture.IsPlanColumn(reader) &&
                                await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                firstRow = await capture.ReadCandidateAsync(reader, cancellationToken).ConfigureAwait(false);
                                if (firstRow is null)
                                {
                                    continue;
                                }
                            }

                            resultSets++;
                            int columnCount = Math.Min(reader.FieldCount, ColumnLimit);
                            var names = Enumerable.Range(0, columnCount).Select(reader.GetName).ToArray();
                            var format = Enumerable.Range(0, columnCount).Select(reader.GetDataTypeName).ToArray();
                            await publish(new ResultStarted(names, source?.ReadOrigins(names, reader.FieldCount))).ConfigureAwait(false);
                            var rows = new List<ResultRow>(64);
                            bool shortened = reader.FieldCount > columnCount;
                            long read = 0, retained = 0;
                            int bytes = 0;
                            long publishedAt = Stopwatch.GetTimestamp();
                            try
                            {
                                while (firstRow is not null || await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                                {
                                    read++;
                                    if (limit is > 0 && retained >= limit)
                                    {
                                        continue;
                                    }

                                    var row = firstRow ?? await ReadRowAsync(reader, format, cancellationToken).ConfigureAwait(false);
                                    firstRow = null;
                                    shortened |= Enumerable.Range(0, columnCount).Any(row.IsTruncated);
                                    retained++;
                                    rows.Add(row);
                                    bytes += row.EstimatedBytes;
                                    if (read == 1 || rows.Count == 64 || bytes >= 2 * 1024 * 1024 ||
                                        Stopwatch.GetElapsedTime(publishedAt).TotalMilliseconds >= 50)
                                    {
                                        await PublishRowsAsync(rows, publish).ConfigureAwait(false);
                                        await PublishMessagesAsync().ConfigureAwait(false);
                                        bytes = 0;
                                        publishedAt = Stopwatch.GetTimestamp();
                                    }
                                }
                            }
                            finally
                            {
                                await PublishRowsAsync(rows, publish).ConfigureAwait(false);
                            }

                            bool capped = read > retained;
                            await publish(new ResultFinished(read, shortened, capped ? retained : null)).ConfigureAwait(false);
                            totalRows += read;
                            retainedRows += retained;
                            previewLimited |= shortened;
                        }
                        while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));

                        if (reader.RecordsAffected >= 0)
                        {
                            affectedRows += reader.RecordsAffected;
                            anyAffected = true;
                        }
                    }
                    catch (SqlException exception) when (IsClientCancellation(exception, cancellationToken))
                    {
                        throw new OperationCanceledException("SQL Server cancelled the current command.", exception, cancellationToken);
                    }
                    catch (SqlException exception)
                    {
                        throw new SqlServerQueryException(exception, batch.FirstLine);
                    }
                    catch
                    {
                        command.Cancel();
                        throw;
                    }
                    finally
                    {
                        activeCommand = null;
                    }
                }
            }
        }
        finally
        {
            _connection.InfoMessage -= OnInfo;
            await PublishMessagesAsync().ConfigureAwait(false);
        }

        return new QuerySummary(totalRows, resultSets, anyAffected ? affectedRows : null, previewLimited,
            retainedRows < totalRows ? retainedRows : null);

        void OnInfo(object sender, SqlInfoMessageEventArgs args)
        {
            foreach (SqlError error in args.Errors)
            {
                messages.Enqueue(new QueryMessage(error.Message));
            }
        }

        async ValueTask PublishMessagesAsync()
        {
            while (messages.TryDequeue(out var message))
            {
                await publish(message).ConfigureAwait(false);
            }
        }
    }

    public async Task<ExecutionPlan> ExplainAsync(string sql, CancellationToken token)
    {
        if (!SqlServerLanguage.IsExplainable(sql))
        {
            throw new InvalidOperationException("Select one SELECT, INSERT, UPDATE, DELETE, or MERGE statement to explain.");
        }

        var plans = new List<string>();
        try
        {
            await SetShowplanAsync(true, token).ConfigureAwait(false);
            using var probe = new SqlCommand("SELECT 1;", _connection);
            if (await probe.ExecuteScalarAsync(token).ConfigureAwait(false) is not string proof)
            {
                throw new InvalidOperationException("SQL Server could not confirm estimated plan mode.");
            }
            _ = SqlServerPlan.Read([proof]);

            using var command = new SqlCommand(sql, _connection);
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token).ConfigureAwait(false);
            do
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    plans.Add(reader.GetString(0));
                }
            }
            while (await reader.NextResultAsync(token).ConfigureAwait(false));
        }
        catch (SqlException exception) when (IsClientCancellation(exception, token))
        {
            throw new OperationCanceledException("SQL Server cancelled estimated plan generation.", exception, token);
        }
        finally
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await SetShowplanAsync(false, cleanup.Token).ConfigureAwait(false);
            }
            catch
            {
                _usable = false;
            }
        }

        if (!IsConnected)
        {
            throw new InvalidOperationException("The tab session was closed because SQL Server could not restore execution mode.");
        }
        return SqlServerPlan.Read(plans);
    }

    private async Task SetShowplanAsync(bool enabled, CancellationToken token)
    {
        using var command = new SqlCommand(enabled ? "SET SHOWPLAN_XML ON;" : "SET SHOWPLAN_XML OFF;", _connection)
        {
            CommandTimeout = 3
        };
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private static bool IsClientCancellation(SqlException exception, CancellationToken token) =>
        token.IsCancellationRequested && exception.Errors.Count > 0 &&
        exception.Errors.Cast<SqlError>().All(error => error is { Number: 0, State: 0, Class: <= 11 });

    internal static async Task<ResultRow> ReadRowAsync(SqlDataReader reader, string[] types, CancellationToken token)
    {
        var values = new string?[types.Length];
        bool[]? truncated = null;
        for (int ordinal = 0; ordinal < types.Length; ordinal++)
        {
            if (await reader.IsDBNullAsync(ordinal, token).ConfigureAwait(false))
            {
                continue;
            }

            bool shortened = false;
            string value;
            string type = types[ordinal].ToLowerInvariant();
            switch (type)
            {
                case "timestamp" or "rowversion":
                    value = "0x" + Convert.ToHexString(reader.GetSqlBinary(ordinal).Value);
                    break;
                case "binary" or "varbinary" or "image" or "geography" or "geometry" or "hierarchyid":
                    using (var stream = reader.GetStream(ordinal))
                    {
                        byte[] bytes = new byte[BinaryLimit + 1];
                        int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
                        shortened = count > BinaryLimit;
                        value = "0x" + Convert.ToHexString(bytes.AsSpan(0, Math.Min(count, BinaryLimit)));
                    }
                    break;
                case "char" or "nchar" or "varchar" or "nvarchar" or "text" or "ntext":
                    using (var text = reader.GetTextReader(ordinal))
                    {
                        char[] chars = new char[TextLimit + 1];
                        int count = await text.ReadBlockAsync(chars.AsMemory(), token).ConfigureAwait(false);
                        shortened = count > TextLimit;
                        value = new string(chars, 0, Math.Min(count, TextLimit));
                    }
                    break;
                case "xml":
                    using (var xml = reader.GetXmlReader(ordinal))
                    using (var preview = new PreviewWriter())
                    {
                        using (var writer = XmlWriter.Create(preview, new XmlWriterSettings
                        {
                            ConformanceLevel = ConformanceLevel.Fragment,
                            OmitXmlDeclaration = true
                        }))
                        {
                            writer.WriteNode(xml, defattr: true);
                        }
                        value = preview.Text.ToString();
                        shortened = preview.Clipped;
                    }
                    break;
                case "decimal" or "numeric":
                    value = reader.GetSqlDecimal(ordinal).ToString();
                    break;
                default:
                    object item = type == "sql_variant" ? reader.GetSqlValue(ordinal) :
                        type == "json" ? reader.GetSqlJson(ordinal) : reader.GetValue(ordinal);
                    value = item switch
                    {
                        DateTime date when types[ordinal] == "date" => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
                        DateTimeOffset date => date.ToString("O", CultureInfo.InvariantCulture),
                        TimeSpan time => time.ToString("c", CultureInfo.InvariantCulture),
                        bool boolean => boolean ? "1" : "0",
                        SqlBoolean boolean => boolean.Value ? "1" : "0",
                        SqlJson json => json.Value,
                        SqlDecimal number => number.ToString(),
                        SqlVector<float> vector => JsonSerializer.Serialize(vector.Memory.ToArray()),
                        SqlVector<Half> vector => JsonSerializer.Serialize(vector.Memory.ToArray()),
                        byte[] bytes => "0x" + Convert.ToHexString(bytes),
                        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                        _ => item.ToString() ?? ""
                    };
                    shortened = value.Length > TextLimit;
                    if (shortened)
                    {
                        value = value[..TextLimit];
                    }
                    break;
            }

            if (shortened)
            {
                (truncated ??= new bool[types.Length])[ordinal] = true;
            }
            values[ordinal] = value;
        }
        return new ResultRow(values, truncated);
    }

    private static async ValueTask PublishRowsAsync(List<ResultRow> rows, Func<QueryUpdate, ValueTask> publish)
    {
        if (rows.Count > 0)
        {
            var update = new RowsReceived(rows.ToArray());
            rows.Clear();
            await publish(update).ConfigureAwait(false);
        }
    }

    private sealed class PreviewWriter : StringWriter
    {
        internal StringBuilder Text => GetStringBuilder();
        internal bool Clipped { get; private set; }

        public override void Write(char value)
        {
            if (Text.Length == TextLimit)
            {
                Clipped = true;
                return;
            }
            Text.Append(value);
        }

        public override void Write(string? value) => Write(value.AsSpan());

        public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));

        public override void Write(ReadOnlySpan<char> buffer)
        {
            int count = Math.Min(buffer.Length, TextLimit - Text.Length);
            Clipped |= count < buffer.Length;
            Text.Append(buffer[..count]);
        }
    }
}

public sealed class SqlServerQueryException(SqlException cause, int firstLine)
    : Exception(string.Join(Environment.NewLine, cause.Errors.Cast<SqlError>().Select(error =>
        $"SQL Server {error.Number} (severity {error.Class}, state {error.State}{Location(error, firstLine)}): {error.Message}")), cause)
{
    public bool IsTimeout => cause.Number == -2;

    private static string Location(SqlError error, int firstLine) => !string.IsNullOrEmpty(error.Procedure)
        ? $", {error.Procedure} line {error.LineNumber}"
        : error.LineNumber > 0 ? $", line {firstLine + error.LineNumber - 1}" : "";
}
