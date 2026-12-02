using System.Data;
using System.Diagnostics;
using System.Globalization;
using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlSession : ITransactionSession
{
    private const int PreviewColumnLimit = 256;
    private const int RowsPerBatch = 64;
    private const int BytesPerBatch = 2 * 1024 * 1024;
    private const int CellCharacterLimit = 2_048;
    private const int BinaryByteLimit = 128;

    private readonly MySqlConnection _connection;
    private int? _appliedSelectLimit;
    private readonly Dictionary<(string Schema, string Table), ResultEditMetadata> _resultEditMetadata = [];

    private MySqlSession(MySqlConnection connection, MySqlConnection transactionObserver)
    {
        _connection = connection;
        _transactionObserver = transactionObserver;
        ServerVersion = connection.ServerVersion;
    }

    public string ServerVersion { get; }
    public string? CurrentDatabase => IsConnected ? _connection.Database : null;
    public bool IsConnected => _connection.State == ConnectionState.Open;

    public static Task<MySqlSession> ConnectAsync(
        MySqlConnectionOptions options,
        CancellationToken cancellationToken) => ConnectAsync(options, options.Database, cancellationToken);

    public static async Task<MySqlSession> ConnectAsync(
        MySqlConnectionOptions options,
        string? database,
        CancellationToken cancellationToken)
    {
        var connection = CreateConnection(options, database);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return new MySqlSession(connection, CreateConnection(options, database: null));
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static MySqlConnection CreateConnection(MySqlConnectionOptions options, string? database, bool noBackslashEscapes = false) =>
        new(new MySqlConnectionStringBuilder
        {
            Server = options.Host,
            Port = options.Port,
            UserID = options.User,
            Password = options.Password,
            Database = database ?? "",
            SslMode = options.TlsMode == MySqlTlsMode.VerifyIdentity ? MySqlSslMode.VerifyFull : MySqlSslMode.Required,
            SslCa = options.TlsMode == MySqlTlsMode.VerifyIdentity ? options.CaCertificateFile : "",
            ConnectionTimeout = 8,
            DefaultCommandTimeout = 30,
            CancellationTimeout = 2,
            Pooling = false,
            AllowUserVariables = true,
            NoBackslashEscapes = noBackslashEscapes,
            AllowZeroDateTime = true,
            TreatTinyAsBoolean = false,
            GuidFormat = MySqlGuidFormat.None,
            UseAffectedRows = true
        }.ConnectionString);

    public Task ChangeDatabaseAsync(string database, CancellationToken cancellationToken) =>
        _connection.ChangeDatabaseAsync(database, cancellationToken);

    public async Task<QuerySummary> ExecuteAsync(
        string sql,
        Func<QueryUpdate, ValueTask> publish,
        CancellationToken cancellationToken,
        int? defaultSelectLimit = null)
    {
        _resultEditMetadata.Clear();
        await ApplyDefaultSelectLimitAsync(defaultSelectLimit, cancellationToken).ConfigureAwait(false);
        using var command = new MySqlCommand(sql, _connection);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
            .ConfigureAwait(false);

        long totalRows = 0;
        int setCount = 0;
        bool anyPreviewLimited = false;
        bool editableSelect = MySqlUpdateGuard.IsSingleSelect(sql);
        var binaryBuffer = new byte[BinaryByteLimit];

        do
        {
            if (reader.FieldCount == 0)
            {
                continue;
            }

            setCount++;
            int columnCount = Math.Min(reader.FieldCount, PreviewColumnLimit);
            var columnTypes = new string[columnCount];
            var fieldTypes = new Type[columnCount];
            var names = new string[columnCount];
            var origins = editableSelect ? new ResultColumnOrigin?[columnCount] : null;
            var schema = editableSelect ? reader.GetColumnSchema() : null;
            for (int index = 0; index < columnCount; index++)
            {
                names[index] = reader.GetName(index);
                columnTypes[index] = reader.GetDataTypeName(index);
                fieldTypes[index] = reader.GetFieldType(index);
                if (schema?[index] is MySqlDbColumn
                    {
                        BaseSchemaName: { Length: > 0 } schemaName, BaseTableName: { Length: > 0 } tableName,
                        BaseColumnName: { Length: > 0 } columnName, TableName: { Length: > 0 } tableAlias
                    })
                {
                    origins![index] = new ResultColumnOrigin(schemaName, tableName, columnName, tableAlias);
                }
            }

            await PublishAsync(new ResultStarted(names, origins)).ConfigureAwait(false);
            long rowsRead = 0;
            bool previewLimited = columnCount < reader.FieldCount;
            var batch = new List<ResultRow>(RowsPerBatch);
            int batchBytes = 0;
            long lastPublish = Stopwatch.GetTimestamp();

            try
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rowsRead++;
                    var values = new string?[columnCount];
                    bool[]? truncated = null;
                    for (int index = 0; index < columnCount; index++)
                    {
                        values[index] = FormatValue(reader, index, fieldTypes[index], columnTypes[index], binaryBuffer, out bool shortened);
                        if (shortened)
                        {
                            (truncated ??= new bool[columnCount])[index] = true;
                            previewLimited = true;
                        }
                    }

                    var row = new ResultRow(values, truncated);
                    batch.Add(row);
                    batchBytes += row.EstimatedBytes;
                    if (rowsRead == 1 || batch.Count == RowsPerBatch || batchBytes >= BytesPerBatch ||
                        Stopwatch.GetElapsedTime(lastPublish).TotalMilliseconds >= 50)
                    {
                        await PublishRowsAsync(batch, PublishAsync).ConfigureAwait(false);
                        batchBytes = 0;
                        lastPublish = Stopwatch.GetTimestamp();
                    }
                }
            }
            finally
            {
                if (batch.Count > 0)
                {
                    await PublishRowsAsync(batch, PublishAsync).ConfigureAwait(false);
                }
            }

            await PublishAsync(new ResultFinished(rowsRead, previewLimited)).ConfigureAwait(false);

            totalRows += rowsRead;
            anyPreviewLimited |= previewLimited;
        }
        while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));

        return new QuerySummary(totalRows, setCount, ReadAffectedRows(reader), anyPreviewLimited);

        async ValueTask PublishAsync(QueryUpdate update)
        {
            try
            {
                await publish(update).ConfigureAwait(false);
            }
            catch
            {
                // Stop the server read if the client can no longer store or display the results.
                command.Cancel();
                throw;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await _transactionObserver.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task<MySqlExecutionPlan> ExplainAsync(
        string sql, CancellationToken cancellationToken, int? defaultSelectLimit = null)
    {
        string explain = MySqlStatements.Explain(sql);
        await ApplyDefaultSelectLimitAsync(defaultSelectLimit, cancellationToken).ConfigureAwait(false);
        using var command = new MySqlCommand(explain, _connection);
        object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result is string json
            ? MySqlExecutionPlan.FromJson(json)
            : throw new InvalidOperationException("MySQL did not return a JSON execution plan.");
    }

    public async Task<ExecutionPlan> CaptureActualPlanAsync(
        string sql, CancellationToken token, int? defaultSelectLimit = null)
    {
        string analyze = MySqlStatements.Analyze(sql, ServerVersion);
        await ApplyDefaultSelectLimitAsync(defaultSelectLimit, token).ConfigureAwait(false);
        using var command = new MySqlCommand(analyze, _connection);
        object? result = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return result is string tree
            ? MySqlActualPlan.Read(tree)
            : throw new InvalidOperationException("MySQL did not return its actual execution plan.");
    }

    public async Task<MySqlResultEdit> PrepareResultEditAsync(
        IReadOnlyList<ResultColumnOrigin?> origins, ResultRow row, int ordinal, CancellationToken cancellationToken)
    {
        var target = origins[ordinal] ?? throw new InvalidOperationException("The selected cell has no source table column.");
        var key = (target.Schema, target.Table);
        if (!_resultEditMetadata.TryGetValue(key, out var metadata))
        {
            metadata = await ReadEditMetadataAsync(target, cancellationToken).ConfigureAwait(false);
            _resultEditMetadata[key] = metadata;
        }
        return MySqlResultEdit.Create(target, origins, row, ordinal, metadata);
    }

    public async Task<int> ApplyResultEditAsync(
        MySqlResultEdit edit, string? value, CancellationToken cancellationToken)
    {
        var metadata = await ReadEditMetadataAsync(edit.Target, cancellationToken).ConfigureAwait(false);
        edit.VerifyMetadata(metadata);
        using var command = new MySqlCommand(edit.BuildSql(value), _connection);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ApplyResultUpdatesAsync(IReadOnlyList<MySqlResultUpdate> updates,
        Action<MySqlResultUpdate> rowApplied, CancellationToken cancellationToken,
        Action<MySqlResultUpdate, ResultRow>? rowReadBack = null)
    {
        var currentMetadata = new Dictionary<(string Schema, string Table), ResultEditMetadata>();
        foreach (var change in updates.SelectMany(update => update.Changes))
        {
            var target = change.Edit.Target;
            var key = (target.Schema, target.Table);
            if (!currentMetadata.TryGetValue(key, out var metadata))
            {
                metadata = await ReadEditMetadataAsync(target, cancellationToken).ConfigureAwait(false);
                currentMetadata.Add(key, metadata);
                _resultEditMetadata[key] = metadata;
            }
            change.Edit.VerifyMetadata(metadata);
        }

        for (int index = 0; index < updates.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var update = updates[index];
            using var command = new MySqlCommand(update.Sql, _connection);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                throw new InvalidOperationException($"Update {index + 1} affected no rows. The original row or values may have changed.");
            }
            rowApplied(update);
            if (rowReadBack is not null)
            {
                rowReadBack(update, await ReadUpdatedRowAsync(update, cancellationToken).ConfigureAwait(false));
            }
        }
    }

    private async Task<ResultRow> ReadUpdatedRowAsync(MySqlResultUpdate update, CancellationToken cancellationToken)
    {
        using var command = new MySqlCommand(update.ReadBackSql, _connection);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The update ran, but the row could not be read back. Rerun the query to refresh it.");
        }

        var values = new string?[reader.FieldCount];
        bool[]? truncated = null;
        var binaryBuffer = new byte[BinaryByteLimit];
        for (int ordinal = 0; ordinal < values.Length; ordinal++)
        {
            values[ordinal] = FormatValue(reader, ordinal, reader.GetFieldType(ordinal), reader.GetDataTypeName(ordinal), binaryBuffer,
                out bool shortened);
            if (shortened)
            {
                (truncated ??= new bool[values.Length])[ordinal] = true;
            }
        }
        return new ResultRow(values, truncated);
    }

    private async Task<ResultEditMetadata> ReadEditMetadataAsync(ResultColumnOrigin target, CancellationToken cancellationToken)
    {
        string table = MySqlStatements.QualifiedName(target.Schema, target.Table);
        using var columnsCommand = new MySqlCommand($"SHOW FULL COLUMNS FROM {table}", _connection);
        var columns = new List<ResultEditColumn>();
        await using (var reader = await columnsCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                columns.Add(new ResultEditColumn(reader.GetString("Field"), reader.GetString("Type"),
                    reader.GetString("Null") == "YES", reader.GetString("Extra"),
                    reader.IsDBNull("Collation") ? null : reader.GetString("Collation")));
            }
        }

        using var indexCommand = new MySqlCommand($"SHOW INDEX FROM {table} WHERE Key_name = 'PRIMARY'", _connection);
        var keyColumns = new SortedDictionary<int, string>();
        await using (var reader = await indexCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                keyColumns.Add(reader.GetInt32("Seq_in_index"), reader.GetString("Column_name"));
            }
        }

        return new ResultEditMetadata(columns, keyColumns.Values.ToArray());
    }

    private async Task ApplyDefaultSelectLimitAsync(int? defaultSelectLimit, CancellationToken cancellationToken)
    {
        if (defaultSelectLimit is not int limit || _appliedSelectLimit == limit)
        {
            return;
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        using var command = new MySqlCommand("SET SESSION sql_select_limit = @rowLimit", _connection);
        command.Parameters.AddWithValue("@rowLimit", limit);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _appliedSelectLimit = limit;
    }

    private static ValueTask PublishRowsAsync(List<ResultRow> batch, Func<QueryUpdate, ValueTask> publish)
    {
        var update = new RowsReceived(batch.ToArray());
        batch.Clear();
        return publish(update);
    }

    private static string? FormatValue(
        MySqlDataReader reader, int index, Type fieldType, string columnType, byte[] binaryBuffer, out bool shortened)
    {
        shortened = false;
        if (reader.IsDBNull(index))
        {
            return null;
        }

        if (fieldType == typeof(byte[]))
        {
            long length = reader.GetBytes(index, 0, null, 0, 0);
            int count = (int)Math.Min(length, binaryBuffer.Length);
            reader.GetBytes(index, 0, binaryBuffer, 0, count);
            string hex = "0x" + Convert.ToHexString(binaryBuffer.AsSpan(0, count));
            shortened = count < length;
            return count < length ? hex + "…" : hex;
        }

        if (fieldType == typeof(decimal))
        {
            return reader.GetMySqlDecimal(index).ToString();
        }

        string text = reader.GetValue(index) switch
        {
            MySqlDateTime date => FormatDateTime(date, columnType == "DATE"),
            IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
            object value => value.ToString() ?? ""
        };

        if (text.Length <= CellCharacterLimit)
        {
            return text;
        }

        shortened = true;
        int end = char.IsHighSurrogate(text[CellCharacterLimit - 1]) ? CellCharacterLimit - 1 : CellCharacterLimit;
        return string.Concat(text.AsSpan(0, end), "…");
    }

    private static string FormatDateTime(MySqlDateTime value, bool dateOnly)
    {
        string date = FormattableString.Invariant($"{value.Year:D4}-{value.Month:D2}-{value.Day:D2}");
        if (dateOnly)
        {
            return date;
        }

        string time = FormattableString.Invariant($"{value.Hour:D2}:{value.Minute:D2}:{value.Second:D2}");
        return value.Microsecond == 0
            ? $"{date} {time}"
            : FormattableString.Invariant($"{date} {time}.{value.Microsecond:D6}");
    }

    private static int? ReadAffectedRows(MySqlDataReader reader)
    {
        try
        {
            int rows = reader.RecordsAffected;
            return rows >= 0 ? rows : null;
        }
        catch (OverflowException)
        {
            // The provider exposes a 32-bit count even when the server reports a larger value.
            return null;
        }
    }
}
