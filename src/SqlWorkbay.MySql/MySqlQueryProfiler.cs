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

public sealed class MySqlQueryProfiler(MySqlConnectionOptions options)
{
    private const string ProfilerComment = "/* SQL Workbay Query Profiler */ ";
    private const string PreviousProfilerComment = "/* OpenSQL Query Profiler */ ";
    private const string History = "events_statements_history";
    private const string LongHistory = "events_statements_history_long";

    public async Task<MySqlProfileSnapshot> ReadAsync(MySqlProfilerMode mode, CancellationToken cancellationToken)
    {
        await using var connection = MySqlSession.CreateConnection(options, database: null);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var enabledCommand = CreateCommand(connection, "SELECT IF(@@GLOBAL.performance_schema, 1, 0)");
        object? enabled = await enabledCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (!Convert.ToBoolean(enabled, CultureInfo.InvariantCulture))
        {
            return Unavailable("Performance Schema is disabled on this server.");
        }

        var consumers = await ReadConsumersAsync(connection, cancellationToken).ConfigureAwait(false);
        bool instrumentationOn = consumers is null || consumers.Contains("global_instrumentation");
        if (mode == MySqlProfilerMode.TopStatements)
        {
            if (!instrumentationOn || consumers is not null && !consumers.Contains("statements_digest"))
            {
                return Unavailable("Statement digests are disabled in Performance Schema.");
            }
            return await ReadTopAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        if (!instrumentationOn || consumers is not null && (!consumers.Contains("thread_instrumentation") ||
            !consumers.Contains("events_statements_current") ||
            !consumers.Contains(History) && !consumers.Contains(LongHistory)))
        {
            return Unavailable("Statement history is disabled in Performance Schema.");
        }

        if (consumers?.Contains(LongHistory) == true)
        {
            var snapshot = await ReadRecentAsync(connection, LongHistory, cancellationToken).ConfigureAwait(false);
            if (snapshot.UnavailableReason is null || !consumers.Contains(History))
            {
                return snapshot;
            }
        }
        return await ReadRecentAsync(connection, History, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<HashSet<string>?> ReadConsumersAsync(MySqlConnection connection, CancellationToken token)
    {
        using var command = CreateCommand(connection, """
            SELECT NAME FROM performance_schema.setup_consumers
            WHERE ENABLED = 'YES' AND NAME IN (
                'global_instrumentation', 'thread_instrumentation', 'events_statements_current',
                'events_statements_history', 'events_statements_history_long', 'statements_digest')
            """);
        try
        {
            var enabled = new HashSet<string>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                enabled.Add(reader.GetString(0));
            }
            return enabled;
        }
        catch (MySqlException exception) when (IsReadAccessDenied(exception))
        {
            // Restricted accounts may be able to read statement tables without being able to inspect consumers.
            return null;
        }
    }

    private static Task<MySqlProfileSnapshot> ReadRecentAsync(MySqlConnection connection, string table, CancellationToken token) =>
        ReadRowsAsync(connection, $"""
            SELECT THREAD_ID, EVENT_ID, CURRENT_SCHEMA, LEFT(SQL_TEXT, 4096), TIMER_WAIT,
                   ROWS_EXAMINED, ROWS_SENT, ROWS_AFFECTED, ERRORS, MESSAGE_TEXT
            FROM performance_schema.{table}
            WHERE SQL_TEXT IS NOT NULL AND SQL_TEXT NOT LIKE '{ProfilerComment}%'
              AND SQL_TEXT NOT LIKE '{PreviousProfilerComment}%'
              AND SQL_TEXT NOT LIKE '{MySqlCatalog.DiagnosticsMarker}%'
            ORDER BY TIMER_END DESC, THREAD_ID DESC, EVENT_ID DESC
            LIMIT 200
            """,
            table == LongHistory ? "Server statement history" : "Per-thread statement history",
            reader =>
            {
                ulong thread = reader.GetUInt64(0);
                ulong eventId = reader.GetUInt64(1);
                return new MySqlProfileRow($"{thread}/{eventId}", OptionalString(reader, 2), reader.GetString(3),
                    thread, null, ReadMilliseconds(reader, 4), null, reader.GetUInt64(5), reader.GetUInt64(6),
                    reader.GetUInt64(7), reader.GetUInt64(8), OptionalString(reader, 9));
            }, token);

    private static Task<MySqlProfileSnapshot> ReadTopAsync(MySqlConnection connection, CancellationToken token) =>
        ReadRowsAsync(connection, $"""
            SELECT SCHEMA_NAME, DIGEST, LEFT(DIGEST_TEXT, 4096), COUNT_STAR, SUM_TIMER_WAIT, AVG_TIMER_WAIT,
                   SUM_ROWS_EXAMINED, SUM_ROWS_SENT, SUM_ROWS_AFFECTED, SUM_ERRORS
            FROM performance_schema.events_statements_summary_by_digest
            WHERE DIGEST IS NOT NULL AND DIGEST_TEXT IS NOT NULL
              AND (QUERY_SAMPLE_TEXT IS NULL OR (QUERY_SAMPLE_TEXT NOT LIKE '{ProfilerComment}%'
                AND QUERY_SAMPLE_TEXT NOT LIKE '{PreviousProfilerComment}%'
                AND QUERY_SAMPLE_TEXT NOT LIKE '{MySqlCatalog.DiagnosticsMarker}%'))
            ORDER BY SUM_TIMER_WAIT DESC, SCHEMA_NAME, DIGEST
            LIMIT 200
            """, "Statement digests by total duration", reader =>
            {
                string? database = OptionalString(reader, 0);
                return new MySqlProfileRow($"{database}\0{reader.GetString(1)}", database, reader.GetString(2),
                    null, reader.GetUInt64(3), ReadMilliseconds(reader, 4), ReadMilliseconds(reader, 5),
                    reader.GetUInt64(6), reader.GetUInt64(7), reader.GetUInt64(8), reader.GetUInt64(9));
            }, token);

    private static async Task<MySqlProfileSnapshot> ReadRowsAsync(MySqlConnection connection, string sql, string source,
        Func<MySqlDataReader, MySqlProfileRow> read, CancellationToken token)
    {
        using var command = CreateCommand(connection, sql);
        try
        {
            var rows = new List<MySqlProfileRow>();
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                rows.Add(read(reader));
            }
            return new MySqlProfileSnapshot(rows, source);
        }
        catch (MySqlException exception) when (IsReadAccessDenied(exception))
        {
            return Unavailable("Read access to the Performance Schema statement tables is required.");
        }
    }

    private static MySqlCommand CreateCommand(MySqlConnection connection, string sql) =>
        new(ProfilerComment + sql, connection) { CommandTimeout = 10 };

    private static bool IsReadAccessDenied(MySqlException exception) => exception.Number is 1044 or 1142 or 1143 or 1227;

    private static MySqlProfileSnapshot Unavailable(string reason) => new([], "", reason);

    private static string? OptionalString(MySqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);

    private static double? ReadMilliseconds(MySqlDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetUInt64(index) / 1_000_000_000d;
}
