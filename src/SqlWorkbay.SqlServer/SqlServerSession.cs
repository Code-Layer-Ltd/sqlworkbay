using System.Collections.Concurrent;
using System.Data;
using System.Data.SqlTypes;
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

public sealed partial class SqlServerSession
{
    private const int ColumnLimit = 256;
    private const int TextLimit = 2048;
    private const int BinaryLimit = 128;
    private readonly SqlConnection Connection;
    private bool Usable = true;

    private SqlServerSession(SqlConnection ConnectionArgument)
    {
        Connection = ConnectionArgument;
        ServerVersion = ConnectionArgument.ServerVersion;
    }

    public string ServerVersion { get; }
    public string? CurrentDatabase => IsConnected ? Connection.Database : null;
    public bool IsConnected => Usable && Connection.State == ConnectionState.Open;

    public static async Task<SqlServerSession> ConnectAsync(
        SqlServerConnectionOptions Options, string? Database, CancellationToken Token)
    {
        string RequestedDatabase = Database ?? Options.Database;
        var Connection = CreateConnection(Options, Database);
        try
        {
            await Connection.OpenAsync(Token).ConfigureAwait(false);
            return new SqlServerSession(Connection);
        }
        catch (SqlException Exception) when (RequestedDatabase.Length > 0 &&
            Exception.Errors.Cast<SqlError>().Any(Error => Error.Number == 4060))
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException(
                $"SQL Server at {Options.Host} couldn't open database \"{RequestedDatabase}\" for this account. " +
                "Check the instance and database name, or clear Database to connect to the account's default database.",
                Exception);
        }
        catch
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal const string ApplicationName = "SQL Workbay";

    internal static SqlConnection CreateConnection(SqlServerConnectionOptions Options, string? Database, string ApplicationNameArgument = ApplicationName)
    {
        var Builder = new SqlConnectionStringBuilder
        {
            DataSource = Options.Port is { } Port ? $"tcp:{Options.Host},{Port}" : Options.Host,
            InitialCatalog = Database ?? Options.Database,
            IntegratedSecurity = Options.IntegratedSecurity,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = Options.TrustServerCertificate,
            HostNameInCertificate = Options.TrustServerCertificate ? "" : Options.CertificateHostName,
            ApplicationName = ApplicationNameArgument,
            PersistSecurityInfo = false,
            // SqlClient 8 enables TCP-only failover by default for remote hosts.
            MultiSubnetFailover = false,
            ConnectTimeout = 8,
            ConnectRetryCount = 0,
            Pooling = false
        };
        if (!Options.IntegratedSecurity)
        {
            Builder.UserID = Options.User;
            Builder.Password = Options.Password;
        }

        return new SqlConnection(Builder.ConnectionString);
    }

    public Task ChangeDatabaseAsync(string Database, CancellationToken Token) =>
        Connection.ChangeDatabaseAsync(Database, Token);

    public Task<QuerySummary> ExecuteAsync(string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int? DefaultSelectLimit = null) =>
        ExecuteScriptAsync(Sql, Publish, Token, DefaultSelectLimit, FirstLine: 1);

    public async Task<QuerySummary> ExecuteScriptAsync(string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int? DefaultSelectLimit, int FirstLine, StructuredValueStore? ValueStore = null) =>
        await ExecuteBatchesAsync(SqlServerLanguage.SplitBatches(Sql, FirstLine), Publish, Token, DefaultSelectLimit, Capture: null, ValueStore)
            .ConfigureAwait(false);

    private async Task<QuerySummary> ExecuteBatchesAsync(IReadOnlyList<SqlServerBatch> Batches, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int? DefaultSelectLimit, ActualPlanCapture? Capture, StructuredValueStore? ValueStore)
    {
        long TotalRows = 0, RetainedRows = 0, AffectedRows = 0;
        int ResultSets = 0;
        bool AnyAffected = false, PreviewLimited = false;
        var Messages = new ConcurrentQueue<QueryMessage>();
        var Destination = Publish;
        SqlCommand? ActiveCommand = null;
        Publish = async Update =>
        {
            try
            {
                await Destination(Update).ConfigureAwait(false);
            }
            catch
            {
                ActiveCommand?.Cancel();
                throw;
            }
        };
        Connection.InfoMessage += OnInfo;
        try
        {
            foreach (var Batch in Batches)
            {
                var Select = SqlServerLanguage.SimpleSelect(Batch.Text);
                int? Limit = Select is { TopRowFilter: null } && Select.OffsetClause?.FetchExpression is null
                    ? DefaultSelectLimit : null;
                for (int Repeat = 0; Repeat < Batch.Repeat; Repeat++)
                {
                    Token.ThrowIfCancellationRequested();
                    var Source = SqlServerProjection.TryCreate(Select, CurrentDatabase);
                    await using var Command = new SqlCommand(Batch.Text, Connection);
                    ActiveCommand = Command;
                    try
                    {
                        await using var Reader = await Command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, Token)
                            .ConfigureAwait(false);
                        do
                        {
                            await PublishMessagesAsync().ConfigureAwait(false);
                            if (Reader.FieldCount == 0)
                            {
                                continue;
                            }

                            ResultRow? FirstRow = null;
                            if (Capture is not null && ActualPlanCapture.IsPlanColumn(Reader) &&
                                await Reader.ReadAsync(Token).ConfigureAwait(false))
                            {
                                FirstRow = await Capture.ReadCandidateAsync(Reader, Token).ConfigureAwait(false);
                                if (FirstRow is null)
                                {
                                    continue;
                                }
                            }

                            ResultSets++;
                            int ColumnCount = Math.Min(Reader.FieldCount, ColumnLimit);
                            var Names = Enumerable.Range(0, ColumnCount).Select(Reader.GetName).ToArray();
                            var Format = Enumerable.Range(0, ColumnCount).Select(Reader.GetDataTypeName).ToArray();
                            await Publish(new ResultStarted(Names, Source?.ReadOrigins(Names, Reader.FieldCount))).ConfigureAwait(false);
                            var Rows = new List<ResultRow>(64);
                            bool Shortened = Reader.FieldCount > ColumnCount;
                            long Read = 0, Retained = 0;
                            long Bytes = 0;
                            long PublishedAt = Stopwatch.GetTimestamp();
                            try
                            {
                                while (FirstRow is not null || await Reader.ReadAsync(Token).ConfigureAwait(false))
                                {
                                    Read++;
                                    if (Limit is > 0 && Retained >= Limit)
                                    {
                                        continue;
                                    }

                                    var Row = FirstRow ?? await ReadRowAsync(Reader, Format, Token, ValueStore).ConfigureAwait(false);
                                    FirstRow = null;
                                    Shortened |= Enumerable.Range(0, ColumnCount).Any(Row.IsTruncated);
                                    Retained++;
                                    Rows.Add(Row);
                                    Bytes += Row.EstimatedBytes + Row.FullValueBytes;
                                    if (Read == 1 || Rows.Count == 64 || Bytes >= 2 * 1024 * 1024 ||
                                        Stopwatch.GetElapsedTime(PublishedAt).TotalMilliseconds >= 50)
                                    {
                                        await PublishRowsAsync(Rows, Publish).ConfigureAwait(false);
                                        await PublishMessagesAsync().ConfigureAwait(false);
                                        Bytes = 0;
                                        PublishedAt = Stopwatch.GetTimestamp();
                                    }
                                }
                            }
                            finally
                            {
                                await PublishRowsAsync(Rows, Publish).ConfigureAwait(false);
                            }

                            bool Capped = Read > Retained;
                            await Publish(new ResultFinished(Read, Shortened, Capped ? Retained : null)).ConfigureAwait(false);
                            TotalRows += Read;
                            RetainedRows += Retained;
                            PreviewLimited |= Shortened;
                        }
                        while (await Reader.NextResultAsync(Token).ConfigureAwait(false));

                        if (Reader.RecordsAffected >= 0)
                        {
                            AffectedRows += Reader.RecordsAffected;
                            AnyAffected = true;
                        }
                    }
                    catch (SqlException Exception) when (IsClientCancellation(Exception, Token))
                    {
                        throw new OperationCanceledException("SQL Server cancelled the current command.", Exception, Token);
                    }
                    catch (SqlException Exception)
                    {
                        var Syntax = Exception.Errors.Cast<SqlError>().FirstOrDefault(Error => Error.Number is 102 or 105 or 156 &&
                            Error.LineNumber > 0 && string.IsNullOrEmpty(Error.Procedure));
                        if (Syntax is not null && SqlServerLanguage.LocateSyntaxError(Batch, Syntax.LineNumber) is { } Range)
                        {
                            await Destination(new QuerySyntaxError(Range, Syntax.Message)).ConfigureAwait(false);
                        }
                        throw new SqlServerQueryException(Exception, Batch.FirstLine);
                    }
                    catch
                    {
                        Command.Cancel();
                        throw;
                    }
                    finally
                    {
                        ActiveCommand = null;
                    }
                }
            }
        }
        finally
        {
            Connection.InfoMessage -= OnInfo;
            await PublishMessagesAsync().ConfigureAwait(false);
        }

        return new QuerySummary(TotalRows, ResultSets, AnyAffected ? AffectedRows : null, PreviewLimited,
            RetainedRows < TotalRows ? RetainedRows : null);

        void OnInfo(object Sender, SqlInfoMessageEventArgs Args)
        {
            foreach (SqlError Error in Args.Errors)
            {
                Messages.Enqueue(new QueryMessage(Error.Message));
            }
        }

        async ValueTask PublishMessagesAsync()
        {
            while (Messages.TryDequeue(out var Message))
            {
                await Publish(Message).ConfigureAwait(false);
            }
        }
    }

    public async Task<ExecutionPlan> ExplainAsync(string Sql, CancellationToken Token)
    {
        if (!SqlServerLanguage.IsExplainable(Sql))
        {
            throw new InvalidOperationException("Select one SELECT, INSERT, UPDATE, DELETE, or MERGE statement to explain.");
        }

        var Plans = new List<string>();
        try
        {
            await SetShowplanAsync(true, Token).ConfigureAwait(false);
            await using var Probe = new SqlCommand("SELECT 1;", Connection);
            if (await Probe.ExecuteScalarAsync(Token).ConfigureAwait(false) is not string Proof)
            {
                throw new InvalidOperationException("SQL Server could not confirm estimated plan mode.");
            }
            _ = SqlServerPlan.Read([Proof]);

            await using var Command = new SqlCommand(Sql, Connection);
            await using var Reader = await Command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, Token).ConfigureAwait(false);
            do
            {
                while (await Reader.ReadAsync(Token).ConfigureAwait(false))
                {
                    Plans.Add(Reader.GetString(0));
                }
            }
            while (await Reader.NextResultAsync(Token).ConfigureAwait(false));
        }
        catch (SqlException Exception) when (IsClientCancellation(Exception, Token))
        {
            throw new OperationCanceledException("SQL Server cancelled estimated plan generation.", Exception, Token);
        }
        finally
        {
            try
            {
                using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await SetShowplanAsync(false, Cleanup.Token).ConfigureAwait(false);
            }
            catch
            {
                Usable = false;
            }
        }

        if (!IsConnected)
        {
            throw new InvalidOperationException("The tab session was closed because SQL Server could not restore execution mode.");
        }
        return SqlServerPlan.Read(Plans);
    }

    private async Task SetShowplanAsync(bool Enabled, CancellationToken Token)
    {
        await using var Command = new SqlCommand(Enabled ? "SET SHOWPLAN_XML ON;" : "SET SHOWPLAN_XML OFF;", Connection)
        {
            CommandTimeout = 3
        };
        await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => Connection.DisposeAsync();

    private static bool IsClientCancellation(SqlException Exception, CancellationToken Token) =>
        Token.IsCancellationRequested && Exception.Errors.Count > 0 &&
        Exception.Errors.Cast<SqlError>().All(Error => Error is { Number: 0, State: 0, Class: <= 11 });

    internal static async Task<ResultRow> ReadRowAsync(SqlDataReader Reader, string[] Types, CancellationToken Token,
        StructuredValueStore? ValueStore = null)
    {
        var Values = new string?[Types.Length];
        bool[]? Truncated = null;
        string?[]? FullValues = null;
        StoredStructuredValue?[]? StoredValues = null;
        for (int Ordinal = 0; Ordinal < Types.Length; Ordinal++)
        {
            if (await Reader.IsDBNullAsync(Ordinal, Token).ConfigureAwait(false))
            {
                continue;
            }

            bool Shortened = false;
            string? Full = null;
            StoredStructuredValue? Stored = null;
            string Value;
            string Type = Types[Ordinal].ToLowerInvariant();
            switch (Type)
            {
                case "timestamp" or "rowversion":
                    Value = "0x" + Convert.ToHexString(Reader.GetSqlBinary(Ordinal).Value);
                    break;
                case "binary" or "varbinary" or "image" or "geography" or "geometry" or "hierarchyid":
                    await using (var Stream = Reader.GetStream(Ordinal))
                    {
                        byte[] Bytes = new byte[BinaryLimit + 1];
                        int Count = await Stream.ReadAtLeastAsync(Bytes, Bytes.Length, false, Token).ConfigureAwait(false);
                        Shortened = Count > BinaryLimit;
                        Value = "0x" + Convert.ToHexString(Bytes.AsSpan(0, Math.Min(Count, BinaryLimit)));
                    }
                    break;
                case "char" or "nchar" or "varchar" or "nvarchar" or "text" or "ntext":
                    using (var Text = Reader.GetTextReader(Ordinal))
                    {
                        char[] Chars = new char[TextLimit + 1];
                        int Count = await Text.ReadBlockAsync(Chars.AsMemory(), Token).ConfigureAwait(false);
                        Shortened = Count > TextLimit;
                        int Length = Shortened && char.IsHighSurrogate(Chars[TextLimit - 1]) ? TextLimit - 1 : Math.Min(Count, TextLimit);
                        Value = new string(Chars, 0, Length);
                        if (Shortened && StructuredResultValue.LooksStructured(Chars.AsSpan(0, Count)))
                        {
                            (Full, Stored) = await StructuredValueWriter.ReadAsync(Text, Chars.AsMemory(0, Count), ValueStore, Token)
                                .ConfigureAwait(false);
                        }
                    }
                    break;
                case "xml":
                    using (var Xml = Reader.GetXmlReader(Ordinal))
                    using (var Buffer = new StructuredValueWriter(TextLimit, ValueStore, Token))
                    {
                        using (var Writer = XmlWriter.Create(Buffer, new XmlWriterSettings
                        {
                            ConformanceLevel = ConformanceLevel.Fragment,
                            OmitXmlDeclaration = true
                        }))
                        {
#pragma warning disable CA1849 // The XML reader from SqlDataReader is used in synchronous mode.
                            Writer.WriteNode(Xml, defattr: true);
#pragma warning restore CA1849
                        }
                        (Value, Full, Stored) = Buffer.Complete();
                        Shortened = Value.Length > TextLimit;
                        if (Shortened)
                        {
                            Value = Value[..(char.IsHighSurrogate(Value[TextLimit - 1]) ? TextLimit - 1 : TextLimit)];
                        }
                    }
                    break;
                case "decimal" or "numeric":
                    Value = Reader.GetSqlDecimal(Ordinal).ToString();
                    break;
                default:
                    object Item = Type == "sql_variant" ? Reader.GetSqlValue(Ordinal) :
                        Type == "json" ? Reader.GetSqlJson(Ordinal) : Reader.GetValue(Ordinal);
                    Value = Item switch
                    {
                        DateTime Date when Types[Ordinal] == "date" => Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        DateTime Date => Date.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
                        DateTimeOffset Date => Date.ToString("O", CultureInfo.InvariantCulture),
                        TimeSpan Time => Time.ToString("c", CultureInfo.InvariantCulture),
                        bool Boolean => Boolean ? "1" : "0",
                        SqlBoolean Boolean => Boolean.Value ? "1" : "0",
                        SqlJson Json => Json.Value,
                        SqlDecimal Number => Number.ToString(),
                        SqlVector<float> Vector => JsonSerializer.Serialize(Vector.Memory.ToArray()),
                        SqlVector<Half> Vector => JsonSerializer.Serialize(Vector.Memory.ToArray()),
                        byte[] Bytes => "0x" + Convert.ToHexString(Bytes),
                        IFormattable Formattable => Formattable.ToString(null, CultureInfo.InvariantCulture),
                        _ => Item.ToString() ?? ""
                    };
                    Shortened = Value.Length > TextLimit;
                    if (Shortened)
                    {
                        if (Value.Length <= StructuredResultValue.MaxCharacters &&
                            (Type == "json" || StructuredResultValue.LooksStructured(Value)))
                        {
                            Full = Value;
                        }
                        Value = Value[..(char.IsHighSurrogate(Value[TextLimit - 1]) ? TextLimit - 1 : TextLimit)];
                    }
                    break;
            }

            if (Shortened)
            {
                (Truncated ??= new bool[Types.Length])[Ordinal] = true;
            }
            if (Full is not null)
            {
                (FullValues ??= new string?[Types.Length])[Ordinal] = Full;
            }
            if (Stored is not null)
            {
                (StoredValues ??= new StoredStructuredValue?[Types.Length])[Ordinal] = Stored;
            }
            Values[Ordinal] = Value;
        }
        return new ResultRow(Values, Truncated, FullValues, StoredValues);
    }

    private static async ValueTask PublishRowsAsync(List<ResultRow> Rows, Func<QueryUpdate, ValueTask> Publish)
    {
        if (Rows.Count > 0)
        {
            var Update = new RowsReceived(Rows.ToArray());
            Rows.Clear();
            await Publish(Update).ConfigureAwait(false);
        }
    }

}

public sealed class SqlServerQueryException(SqlException Cause, int FirstLine)
    : Exception(string.Join(Environment.NewLine, Cause.Errors.Cast<SqlError>().Select(Error =>
        $"SQL Server {Error.Number} (severity {Error.Class}, state {Error.State}{Location(Error, FirstLine)}): {Error.Message}")), Cause)
{
    public bool IsTimeout => Cause.Number == -2;

    private static string Location(SqlError Error, int FirstLine) => !string.IsNullOrEmpty(Error.Procedure)
        ? $", {Error.Procedure} line {Error.LineNumber}"
        : Error.LineNumber > 0 ? $", line {FirstLine + Error.LineNumber - 1}" : "";
}
