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

    private readonly MySqlConnection Connection;
    private int? AppliedSelectLimit;
    private readonly Dictionary<(string Schema, string Table), ResultEditMetadata> ResultEditMetadataCache = [];

    private MySqlSession(MySqlConnection ConnectionArgument, MySqlConnection? TransactionObserverArgument)
    {
        Connection = ConnectionArgument;
        TransactionObserver = TransactionObserverArgument;
        ServerVersion = ConnectionArgument.ServerVersion;
    }

    public string ServerVersion { get; }
    public string? CurrentDatabase => IsConnected ? Connection.Database : null;
    public bool IsConnected => Connection.State == ConnectionState.Open;

    public static Task<MySqlSession> ConnectAsync(
        MySqlConnectionOptions Options,
        CancellationToken Token) => ConnectAsync(Options, Options.Database, Token);

    public static Task<MySqlSession> ConnectAsync(MySqlConnectionOptions Options, string? Database, CancellationToken Token) =>
        ConnectAsync(Options, Database, Token, ObserveTransactions: true);

    internal static async Task<MySqlSession> ConnectAsync(
        MySqlConnectionOptions Options, string? Database, CancellationToken Token, bool ObserveTransactions)
    {
        var Connection = CreateConnection(Options, Database);
        try
        {
            await Connection.OpenAsync(Token).ConfigureAwait(false);
            if (Options.ReadOnly)
            {
                await using var Command = new MySqlCommand("SET SESSION TRANSACTION READ ONLY", Connection);
                await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
            }
            return new MySqlSession(Connection, ObserveTransactions ? CreateConnection(Options, TargetDatabase: null) : null);
        }
        catch
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static MySqlConnection CreateConnection(MySqlConnectionOptions Options, string? TargetDatabase, bool NoBackslashEscapesArgument = false) =>
        new(new MySqlConnectionStringBuilder
        {
            Server = Options.Host,
            Port = Options.Port,
            UserID = Options.User,
            Password = Options.Password,
            Database = TargetDatabase ?? "",
            SslMode = Options.TlsMode == MySqlTlsMode.VerifyIdentity ? MySqlSslMode.VerifyFull : MySqlSslMode.Required,
            SslCa = Options.TlsMode == MySqlTlsMode.VerifyIdentity ? Options.CaCertificateFile : "",
            ConnectionTimeout = 8,
            DefaultCommandTimeout = 30,
            CancellationTimeout = 2,
            Pooling = false,
            AllowUserVariables = true,
            NoBackslashEscapes = NoBackslashEscapesArgument,
            AllowZeroDateTime = true,
            TreatTinyAsBoolean = false,
            GuidFormat = MySqlGuidFormat.None,
            UseAffectedRows = true
        }.ConnectionString);

    public Task ChangeDatabaseAsync(string Database, CancellationToken Token) =>
        Connection.ChangeDatabaseAsync(Database, Token);

    public async Task<QuerySummary> ExecuteAsync(
        string Sql,
        Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token,
        int? DefaultSelectLimit = null)
    {
        ResultEditMetadataCache.Clear();
        await ApplyDefaultSelectLimitAsync(DefaultSelectLimit, Token).ConfigureAwait(false);
        await using var Command = new MySqlCommand(Sql, Connection);
        await using var Reader = await Command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, Token)
            .ConfigureAwait(false);

        long TotalRows = 0;
        int SetCount = 0;
        bool AnyPreviewLimited = false;
        bool EditableSelect = MySqlUpdateGuard.IsSingleSelect(Sql);
        var BinaryBuffer = new byte[BinaryByteLimit];

        do
        {
            if (Reader.FieldCount == 0)
            {
                continue;
            }

            SetCount++;
            int ColumnCount = Math.Min(Reader.FieldCount, PreviewColumnLimit);
            var ColumnTypes = new string[ColumnCount];
            var FieldTypes = new Type[ColumnCount];
            var Names = new string[ColumnCount];
            var Origins = EditableSelect ? new ResultColumnOrigin?[ColumnCount] : null;
            var Schema = EditableSelect ? await Reader.GetColumnSchemaAsync(Token).ConfigureAwait(false) : null;
            for (int Index = 0; Index < ColumnCount; Index++)
            {
                Names[Index] = Reader.GetName(Index);
                ColumnTypes[Index] = Reader.GetDataTypeName(Index);
                FieldTypes[Index] = Reader.GetFieldType(Index);
                if (Schema?[Index] is MySqlDbColumn
                    {
                        BaseSchemaName: { Length: > 0 } SchemaName, BaseTableName: { Length: > 0 } TableName,
                        BaseColumnName: { Length: > 0 } ColumnName, TableName: { Length: > 0 } TableAlias
                    })
                {
                    Origins![Index] = new ResultColumnOrigin(SchemaName, TableName, ColumnName, TableAlias);
                }
            }

            await PublishAsync(new ResultStarted(Names, Origins)).ConfigureAwait(false);
            long RowsRead = 0;
            bool PreviewLimited = ColumnCount < Reader.FieldCount;
            var Batch = new List<ResultRow>(RowsPerBatch);
            long BatchBytes = 0;
            long LastPublish = Stopwatch.GetTimestamp();

            try
            {
                while (await Reader.ReadAsync(Token).ConfigureAwait(false))
                {
                    RowsRead++;
                    var Values = new string?[ColumnCount];
                    bool[]? Truncated = null;
                    string?[]? FullValues = null;
                    for (int Index = 0; Index < ColumnCount; Index++)
                    {
                        Values[Index] = FormatValue(Reader, Index, FieldTypes[Index], ColumnTypes[Index], BinaryBuffer,
                            out bool Shortened, out string? Full);
                        if (Full is not null)
                        {
                            (FullValues ??= new string?[ColumnCount])[Index] = Full;
                        }
                        if (Shortened)
                        {
                            (Truncated ??= new bool[ColumnCount])[Index] = true;
                            PreviewLimited = true;
                        }
                    }

                    var Row = new ResultRow(Values, Truncated, FullValues);
                    Batch.Add(Row);
                    BatchBytes += Row.EstimatedBytes + Row.FullValueBytes;
                    if (RowsRead == 1 || Batch.Count == RowsPerBatch || BatchBytes >= BytesPerBatch ||
                        Stopwatch.GetElapsedTime(LastPublish).TotalMilliseconds >= 50)
                    {
                        await PublishRowsAsync(Batch, PublishAsync).ConfigureAwait(false);
                        BatchBytes = 0;
                        LastPublish = Stopwatch.GetTimestamp();
                    }
                }
            }
            finally
            {
                if (Batch.Count > 0)
                {
                    await PublishRowsAsync(Batch, PublishAsync).ConfigureAwait(false);
                }
            }

            await PublishAsync(new ResultFinished(RowsRead, PreviewLimited)).ConfigureAwait(false);

            TotalRows += RowsRead;
            AnyPreviewLimited |= PreviewLimited;
        }
        while (await Reader.NextResultAsync(Token).ConfigureAwait(false));

        return new QuerySummary(TotalRows, SetCount, ReadAffectedRows(Reader), AnyPreviewLimited);

        async ValueTask PublishAsync(QueryUpdate Update)
        {
            try
            {
                await Publish(Update).ConfigureAwait(false);
            }
            catch
            {
                // Stop the server read if the client can no longer store or display the results.
                Command.Cancel();
                throw;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (TransactionObserver is not null)
            {
                await TransactionObserver.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<MySqlExecutionPlan> ExplainAsync(
        string Sql, CancellationToken Token, int? DefaultSelectLimit = null)
    {
        string Explain = MySqlStatements.Explain(Sql);
        string Json = await ReadPlanDocumentAsync(Explain, "MySQL did not return a JSON execution plan.", Token, DefaultSelectLimit)
            .ConfigureAwait(false);
        return MySqlExecutionPlan.FromJson(Json);
    }

    public async Task<ExecutionPlan> CaptureActualPlanAsync(
        string Sql, CancellationToken Token, int? DefaultSelectLimit = null)
    {
        string Analyze = MySqlStatements.Analyze(Sql, ServerVersion);
        string Tree = await ReadPlanDocumentAsync(Analyze, "MySQL did not return its actual execution plan.", Token, DefaultSelectLimit)
            .ConfigureAwait(false);
        return MySqlActualPlan.Read(Tree);
    }

    internal async Task<string> ReadPlanDocumentAsync(string Sql, string MissingPlanMessage, CancellationToken Token,
        int? DefaultSelectLimit)
    {
        await ApplyDefaultSelectLimitAsync(DefaultSelectLimit, Token).ConfigureAwait(false);
        await using var Command = new MySqlCommand(Sql, Connection);
        object? Result = await Command.ExecuteScalarAsync(Token).ConfigureAwait(false);
        Token.ThrowIfCancellationRequested();
        return Result as string ?? throw new InvalidOperationException(MissingPlanMessage);
    }

    public async Task<MySqlResultEdit> PrepareResultEditAsync(
        IReadOnlyList<ResultColumnOrigin?> Origins, ResultRow Row, int Ordinal, CancellationToken Token)
    {
        var Target = Origins[Ordinal] ?? throw new InvalidOperationException("The selected cell has no source table column.");
        var Key = (Target.Schema, Target.Table);
        if (!ResultEditMetadataCache.TryGetValue(Key, out var Metadata))
        {
            Metadata = await ReadEditMetadataAsync(Target, Token).ConfigureAwait(false);
            ResultEditMetadataCache[Key] = Metadata;
        }
        return MySqlResultEdit.Create(Target, Origins, Row, Ordinal, Metadata);
    }

    public async Task<int> ApplyResultEditAsync(
        MySqlResultEdit Edit, string? Value, CancellationToken Token)
    {
        var Metadata = await ReadEditMetadataAsync(Edit.Target, Token).ConfigureAwait(false);
        Edit.VerifyMetadata(Metadata);
        await using var Command = new MySqlCommand(Edit.BuildSql(Value), Connection);
        return await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
    }

    public async Task ApplyResultUpdatesAsync(IReadOnlyList<MySqlResultUpdate> Updates,
        Action<MySqlResultUpdate> RowApplied, CancellationToken Token,
        Action<MySqlResultUpdate, ResultRow>? RowReadBack = null)
    {
        var CurrentMetadata = new Dictionary<(string Schema, string Table), ResultEditMetadata>();
        foreach (var Change in Updates.SelectMany(Update => Update.Changes))
        {
            var Target = Change.Edit.Target;
            var Key = (Target.Schema, Target.Table);
            if (!CurrentMetadata.TryGetValue(Key, out var Metadata))
            {
                Metadata = await ReadEditMetadataAsync(Target, Token).ConfigureAwait(false);
                CurrentMetadata.Add(Key, Metadata);
                ResultEditMetadataCache[Key] = Metadata;
            }
            Change.Edit.VerifyMetadata(Metadata);
        }

        for (int Index = 0; Index < Updates.Count; Index++)
        {
            Token.ThrowIfCancellationRequested();
            var Update = Updates[Index];
            await using var Command = new MySqlCommand(Update.Sql, Connection);
            if (await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false) == 0)
            {
                throw new InvalidOperationException($"Update {Index + 1} affected no rows. The original row or values may have changed.");
            }
            RowApplied(Update);
            if (RowReadBack is not null)
            {
                RowReadBack(Update, await ReadUpdatedRowAsync(Update, Token).ConfigureAwait(false));
            }
        }
    }

    private async Task<ResultRow> ReadUpdatedRowAsync(MySqlResultUpdate Update, CancellationToken Token)
    {
        await using var Command = new MySqlCommand(Update.ReadBackSql, Connection);
        await using var Reader = await Command.ExecuteReaderAsync(CommandBehavior.SingleRow, Token).ConfigureAwait(false);
        if (!await Reader.ReadAsync(Token).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The update ran, but the row could not be read back. Rerun the query to refresh it.");
        }

        var Values = new string?[Reader.FieldCount];
        bool[]? Truncated = null;
        string?[]? FullValues = null;
        var BinaryBuffer = new byte[BinaryByteLimit];
        for (int Ordinal = 0; Ordinal < Values.Length; Ordinal++)
        {
            Values[Ordinal] = FormatValue(Reader, Ordinal, Reader.GetFieldType(Ordinal), Reader.GetDataTypeName(Ordinal), BinaryBuffer,
                out bool Shortened, out string? Full);
            if (Full is not null)
            {
                (FullValues ??= new string?[Values.Length])[Ordinal] = Full;
            }
            if (Shortened)
            {
                (Truncated ??= new bool[Values.Length])[Ordinal] = true;
            }
        }
        return new ResultRow(Values, Truncated, FullValues);
    }

    private async Task<ResultEditMetadata> ReadEditMetadataAsync(ResultColumnOrigin Target, CancellationToken Token)
    {
        string Table = MySqlStatements.QualifiedName(Target.Schema, Target.Table);
        await using var ColumnsCommand = new MySqlCommand($"SHOW FULL COLUMNS FROM {Table}", Connection);
        var Columns = new List<ResultEditColumn>();
        await using (var Reader = await ColumnsCommand.ExecuteReaderAsync(Token).ConfigureAwait(false))
        {
            while (await Reader.ReadAsync(Token).ConfigureAwait(false))
            {
                Columns.Add(new ResultEditColumn(Reader.GetString("Field"), Reader.GetString("Type"),
                    Reader.GetString("Null") == "YES", Reader.GetString("Extra"),
                    await Reader.IsDBNullAsync("Collation", Token).ConfigureAwait(false) ? null : Reader.GetString("Collation"),
                    !await Reader.IsDBNullAsync("Default", Token).ConfigureAwait(false)));
            }
        }

        await using var IndexCommand = new MySqlCommand($"""
            SHOW INDEX FROM {Table} WHERE Key_name = 'PRIMARY';
            SELECT @@character_set_client, @@character_set_connection;
            """, Connection);
        var KeyColumns = new SortedDictionary<int, string>();
        await using var IndexReader = await IndexCommand.ExecuteReaderAsync(Token).ConfigureAwait(false);
        while (await IndexReader.ReadAsync(Token).ConfigureAwait(false))
        {
            KeyColumns.Add(IndexReader.GetInt32("Seq_in_index"), IndexReader.GetString("Column_name"));
        }

        // Plain literals preserve their UTF-8 bytes when the server reads and interprets them as utf8mb4.
        bool UsePlainLiterals = await IndexReader.NextResultAsync(Token).ConfigureAwait(false) &&
            await IndexReader.ReadAsync(Token).ConfigureAwait(false) &&
            IndexReader.GetString(0) == "utf8mb4" && IndexReader.GetString(1) == "utf8mb4";
        return new ResultEditMetadata(Columns, KeyColumns.Values.ToArray(), UsePlainLiterals);
    }

    private async Task ApplyDefaultSelectLimitAsync(int? DefaultSelectLimit, CancellationToken Token)
    {
        if (DefaultSelectLimit is not int Limit || AppliedSelectLimit == Limit)
        {
            return;
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Limit);
        await using var Command = new MySqlCommand("SET SESSION sql_select_limit = @rowLimit", Connection);
        Command.Parameters.AddWithValue("@rowLimit", Limit);
        await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
        AppliedSelectLimit = Limit;
    }

    private static ValueTask PublishRowsAsync(List<ResultRow> Batch, Func<QueryUpdate, ValueTask> Publish)
    {
        var Update = new RowsReceived(Batch.ToArray());
        Batch.Clear();
        return Publish(Update);
    }

    private static string? FormatValue(
        MySqlDataReader Reader, int Index, Type FieldType, string ColumnType, byte[] BinaryBuffer, out bool Shortened, out string? Full)
    {
        Shortened = false;
        Full = null;
        if (Reader.IsDBNull(Index))
        {
            return null;
        }

        if (FieldType == typeof(byte[]))
        {
            long Length = Reader.GetBytes(Index, 0, null, 0, 0);
            int Count = (int)Math.Min(Length, BinaryBuffer.Length);
            Reader.GetBytes(Index, 0, BinaryBuffer, 0, Count);
            string Hex = "0x" + Convert.ToHexString(BinaryBuffer.AsSpan(0, Count));
            Shortened = Count < Length;
            return Count < Length ? Hex + "…" : Hex;
        }

        if (FieldType == typeof(decimal))
        {
            return Reader.GetMySqlDecimal(Index).ToString();
        }

        string Text = Reader.GetValue(Index) switch
        {
            MySqlDateTime Date => FormatDateTime(Date, ColumnType == "DATE"),
            IFormattable Value => Value.ToString(null, CultureInfo.InvariantCulture),
            object Value => Value.ToString() ?? ""
        };

        if (Text.Length <= CellCharacterLimit)
        {
            return Text;
        }

        Shortened = true;
        if (Text.Length <= StructuredResultValue.MaxCharacters &&
            (ColumnType.Equals("JSON", StringComparison.OrdinalIgnoreCase) || StructuredResultValue.LooksStructured(Text)))
        {
            Full = Text;
        }
        int End = char.IsHighSurrogate(Text[CellCharacterLimit - 1]) ? CellCharacterLimit - 1 : CellCharacterLimit;
        return string.Concat(Text.AsSpan(0, End), "…");
    }

    private static string FormatDateTime(MySqlDateTime Value, bool DateOnly)
    {
        string Date = FormattableString.Invariant($"{Value.Year:D4}-{Value.Month:D2}-{Value.Day:D2}");
        if (DateOnly)
        {
            return Date;
        }

        string Time = FormattableString.Invariant($"{Value.Hour:D2}:{Value.Minute:D2}:{Value.Second:D2}");
        return Value.Microsecond == 0
            ? $"{Date} {Time}"
            : FormattableString.Invariant($"{Date} {Time}.{Value.Microsecond:D6}");
    }

    private static int? ReadAffectedRows(MySqlDataReader Reader)
    {
        try
        {
            int Rows = Reader.RecordsAffected;
            return Rows >= 0 ? Rows : null;
        }
        catch (OverflowException)
        {
            // The provider exposes a 32-bit count even when the server reports a larger value.
            return null;
        }
    }
}
