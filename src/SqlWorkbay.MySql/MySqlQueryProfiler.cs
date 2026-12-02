using System.Globalization;
using MySqlConnector;

namespace SqlWorkbay.MySql;

public enum MySqlProfilerMode { RecentStatements, TopStatements }

public sealed record MySqlProfileRow(
    string Key, string? Database, string Statement, ulong? ThreadId, ulong? Executions,
    double? TotalMilliseconds, double? AverageMilliseconds,
    ulong RowsExamined, ulong RowsSent, ulong RowsAffected, ulong Errors, string? ErrorMessage = null);

public sealed record MySqlProfileSnapshot(
    IReadOnlyList<MySqlProfileRow> Rows, string Source, string? UnavailableReason = null);

public sealed class MySqlQueryProfiler(MySqlConnectionOptions Options)
{
    private const string ProfilerComment = "/* SQL Workbay Query Profiler */ ";
    private const string PreviousProfilerComment = "/* OpenSQL Query Profiler */ ";
    private const string History = "events_statements_history";
    private const string LongHistory = "events_statements_history_long";

    public async Task<MySqlProfileSnapshot> ReadAsync(MySqlProfilerMode Mode, CancellationToken Token)
    {
        await using var Connection = MySqlSession.CreateConnection(Options, TargetDatabase: null);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        await using var EnabledCommand = CreateCommand(Connection, "SELECT IF(@@GLOBAL.performance_schema, 1, 0)");
        object? Enabled = await EnabledCommand.ExecuteScalarAsync(Token).ConfigureAwait(false);
        if (!Convert.ToBoolean(Enabled, CultureInfo.InvariantCulture))
        {
            return Unavailable("Performance Schema is disabled on this server.");
        }

        var Consumers = await ReadConsumersAsync(Connection, Token).ConfigureAwait(false);
        bool InstrumentationOn = Consumers?.Contains("global_instrumentation") != false;
        if (Mode == MySqlProfilerMode.TopStatements)
        {
            if (!InstrumentationOn || (Consumers?.Contains("statements_digest") == false))
            {
                return Unavailable("Statement digests are disabled in Performance Schema.");
            }
            return await ReadTopAsync(Connection, Token).ConfigureAwait(false);
        }

        if (!InstrumentationOn || (Consumers is not null && (!Consumers.Contains("thread_instrumentation") ||
            !Consumers.Contains("events_statements_current") ||
            (!Consumers.Contains(History) && !Consumers.Contains(LongHistory)))))
        {
            return Unavailable("Statement history is disabled in Performance Schema.");
        }

        if (Consumers?.Contains(LongHistory) == true)
        {
            var Snapshot = await ReadRecentAsync(Connection, LongHistory, Token).ConfigureAwait(false);
            if (Snapshot.UnavailableReason is null || !Consumers.Contains(History))
            {
                return Snapshot;
            }
        }
        return await ReadRecentAsync(Connection, History, Token).ConfigureAwait(false);
    }

    private static async Task<HashSet<string>?> ReadConsumersAsync(MySqlConnection Connection, CancellationToken Token)
    {
        await using var Command = CreateCommand(Connection, """
            SELECT NAME FROM performance_schema.setup_consumers
            WHERE ENABLED = 'YES' AND NAME IN (
                'global_instrumentation', 'thread_instrumentation', 'events_statements_current',
                'events_statements_history', 'events_statements_history_long', 'statements_digest')
            """);
        try
        {
            var Enabled = new HashSet<string>(StringComparer.Ordinal);
            await using var Reader = await Command.ExecuteReaderAsync(Token).ConfigureAwait(false);
            while (await Reader.ReadAsync(Token).ConfigureAwait(false))
            {
                Enabled.Add(Reader.GetString(0));
            }
            return Enabled;
        }
        catch (MySqlException Exception) when (IsReadAccessDenied(Exception))
        {
            // Restricted accounts may be able to read statement tables without being able to inspect consumers.
            return null;
        }
    }

    private static Task<MySqlProfileSnapshot> ReadRecentAsync(MySqlConnection Connection, string Table, CancellationToken Token) =>
        ReadRowsAsync(Connection, $"""
            SELECT THREAD_ID, EVENT_ID, CURRENT_SCHEMA, LEFT(SQL_TEXT, 4096), TIMER_WAIT,
                   ROWS_EXAMINED, ROWS_SENT, ROWS_AFFECTED, ERRORS, MESSAGE_TEXT
            FROM performance_schema.{Table}
            WHERE SQL_TEXT IS NOT NULL AND SQL_TEXT NOT LIKE '{ProfilerComment}%'
              AND SQL_TEXT NOT LIKE '{PreviousProfilerComment}%'
              AND SQL_TEXT NOT LIKE '{MySqlCatalog.DiagnosticsMarker}%'
            ORDER BY TIMER_END DESC, THREAD_ID DESC, EVENT_ID DESC
            LIMIT 200
            """,
            Table == LongHistory ? "Server statement history" : "Per-thread statement history",
            Reader =>
            {
                ulong Thread = Reader.GetUInt64(0);
                ulong EventId = Reader.GetUInt64(1);
                return new MySqlProfileRow($"{Thread}/{EventId}", OptionalString(Reader, 2), Reader.GetString(3),
                    Thread, null, ReadMilliseconds(Reader, 4), null, Reader.GetUInt64(5), Reader.GetUInt64(6),
                    Reader.GetUInt64(7), Reader.GetUInt64(8), OptionalString(Reader, 9));
            }, Token);

    private static Task<MySqlProfileSnapshot> ReadTopAsync(MySqlConnection Connection, CancellationToken Token) =>
        ReadRowsAsync(Connection, $"""
            SELECT SCHEMA_NAME, DIGEST, LEFT(DIGEST_TEXT, 4096), COUNT_STAR, SUM_TIMER_WAIT, AVG_TIMER_WAIT,
                   SUM_ROWS_EXAMINED, SUM_ROWS_SENT, SUM_ROWS_AFFECTED, SUM_ERRORS
            FROM performance_schema.events_statements_summary_by_digest
            WHERE DIGEST IS NOT NULL AND DIGEST_TEXT IS NOT NULL
              AND (QUERY_SAMPLE_TEXT IS NULL OR (QUERY_SAMPLE_TEXT NOT LIKE '{ProfilerComment}%'
                AND QUERY_SAMPLE_TEXT NOT LIKE '{PreviousProfilerComment}%'
                AND QUERY_SAMPLE_TEXT NOT LIKE '{MySqlCatalog.DiagnosticsMarker}%'))
            ORDER BY SUM_TIMER_WAIT DESC, SCHEMA_NAME, DIGEST
            LIMIT 200
            """, "Statement digests by total duration", Reader =>
            {
                string? Database = OptionalString(Reader, 0);
                return new MySqlProfileRow($"{Database}\0{Reader.GetString(1)}", Database, Reader.GetString(2),
                    null, Reader.GetUInt64(3), ReadMilliseconds(Reader, 4), ReadMilliseconds(Reader, 5),
                    Reader.GetUInt64(6), Reader.GetUInt64(7), Reader.GetUInt64(8), Reader.GetUInt64(9));
            }, Token);

    private static async Task<MySqlProfileSnapshot> ReadRowsAsync(MySqlConnection Connection, string Sql, string Source,
        Func<MySqlDataReader, MySqlProfileRow> Read, CancellationToken Token)
    {
        await using var Command = CreateCommand(Connection, Sql);
        try
        {
            var Rows = new List<MySqlProfileRow>();
            await using var Reader = await Command.ExecuteReaderAsync(Token).ConfigureAwait(false);
            while (await Reader.ReadAsync(Token).ConfigureAwait(false))
            {
                Rows.Add(Read(Reader));
            }
            return new MySqlProfileSnapshot(Rows, Source);
        }
        catch (MySqlException Exception) when (IsReadAccessDenied(Exception))
        {
            return Unavailable("Read access to the Performance Schema statement tables is required.");
        }
    }

    private static MySqlCommand CreateCommand(MySqlConnection Connection, string Sql) =>
        new(ProfilerComment + Sql, Connection) { CommandTimeout = 10 };

    private static bool IsReadAccessDenied(MySqlException Exception) => Exception.Number is 1044 or 1142 or 1143 or 1227;

    private static MySqlProfileSnapshot Unavailable(string Reason) => new([], "", Reason);

    private static string? OptionalString(MySqlDataReader Reader, int Index) => Reader.IsDBNull(Index) ? null : Reader.GetString(Index);

    private static double? ReadMilliseconds(MySqlDataReader Reader, int Index) =>
        Reader.IsDBNull(Index) ? null : Reader.GetUInt64(Index) / 1_000_000_000d;
}
