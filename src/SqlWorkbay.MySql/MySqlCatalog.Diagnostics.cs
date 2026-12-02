using System.Globalization;
using System.Text;
using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog
{
    internal const string DiagnosticsMarker = "/* SQL Workbay Diagnostics */ ";

    public async Task<ServerHealth> ReadServerHealthAsync(CancellationToken token)
    {
        var status = await ReadMetadataAsync("""
            /* SQL Workbay Diagnostics */ SHOW GLOBAL STATUS WHERE Variable_name IN
            ('Uptime', 'Threads_connected', 'Threads_running', 'Max_used_connections', 'Questions', 'Aborted_connects',
             'Bytes_received', 'Bytes_sent', 'Innodb_buffer_pool_reads', 'Innodb_buffer_pool_read_requests',
             'Innodb_row_lock_current_waits', 'Innodb_deadlocks');
            """, null, row => (Name: row.GetString(0), Text: row.GetString(1)), token).ConfigureAwait(false);
        var counts = status.Where(item => long.TryParse(item.Text, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .ToDictionary(item => item.Name, item => long.Parse(item.Text, CultureInfo.InvariantCulture), StringComparer.OrdinalIgnoreCase);
        long? Read(string name) => counts.TryGetValue(name, out long value) ? value : null;

        var metrics = new List<HealthMetric>();
        Add("Uptime", Read("Uptime"), "s");
        Add("Connected threads", Read("Threads_connected"), "threads");
        Add("Running threads", Read("Threads_running"), "threads");
        Add("Peak connections", Read("Max_used_connections"), "connections");
        Add("Aborted connections", Read("Aborted_connects"), "connections");
        Add("Bytes received", Read("Bytes_received"), "bytes");
        Add("Bytes sent", Read("Bytes_sent"), "bytes");
        Add("Waiting InnoDB row locks", Read("Innodb_row_lock_current_waits"), "locks");
        Add("InnoDB deadlocks", Read("Innodb_deadlocks"), "deadlocks");
        if (Read("Innodb_buffer_pool_read_requests") is > 0 and var requests &&
            Read("Innodb_buffer_pool_reads") is { } reads)
        {
            Add("InnoDB buffer pool hit ratio", Math.Clamp(100d * (1 - (double)reads / requests), 0, 100), "%");
        }

        return new ServerHealth(DateTimeOffset.UtcNow, Read("Uptime"), Read("Questions"), "Statements / sec", metrics,
            "MySQL global status", "Global counters include diagnostic queries and can reset.");

        void Add(string name, double? value, string unit)
        {
            if (value is { } measured)
            {
                metrics.Add(new HealthMetric(name, measured, unit));
            }
        }
    }

    public Task<DiagnosticResult<ServerWait>> ReadServerWaitsAsync(CancellationToken token) =>
        ReadDiagnosticAsync("""
            SELECT EVENT_NAME, COUNT_STAR, SUM_TIMER_WAIT
            FROM performance_schema.events_waits_summary_global_by_event_name
            WHERE COUNT_STAR > 0 AND EVENT_NAME <> 'idle'
            ORDER BY SUM_TIMER_WAIT DESC, EVENT_NAME
            LIMIT 2000;
            """, row => new ServerWait(row.GetString(0), row.GetUInt64(1), row.GetUInt64(2) / 1_000_000_000d), null,
            "Performance Schema wait summaries",
            "Totals cover instrumented waits since startup or the last reset. Disabled instrumentation can leave this list empty.", token);

    public async Task<DiagnosticResult<BlockingWait>> ReadBlockingAsync(CancellationToken token)
    {
        var rowLocks = await ReadDiagnosticAsync("""
            SELECT DISTINCT requester.PROCESSLIST_ID, blocker.PROCESSLIST_ID, requested.OBJECT_SCHEMA,
                CONCAT_WS('.', requested.OBJECT_NAME, requested.INDEX_NAME), requested.LOCK_MODE,
                TIMESTAMPDIFF(MICROSECOND, trx.trx_wait_started, NOW(6)) / 1000.0,
                LEFT(COALESCE(trx.trx_query, requester.PROCESSLIST_INFO), 4000), LEFT(blocker.PROCESSLIST_INFO, 4000)
            FROM performance_schema.data_lock_waits AS w
            JOIN performance_schema.data_locks AS requested
                ON requested.ENGINE = w.ENGINE AND requested.ENGINE_LOCK_ID = w.REQUESTING_ENGINE_LOCK_ID
            LEFT JOIN performance_schema.threads AS requester ON requester.THREAD_ID = w.REQUESTING_THREAD_ID
            LEFT JOIN performance_schema.threads AS blocker ON blocker.THREAD_ID = w.BLOCKING_THREAD_ID
            LEFT JOIN information_schema.innodb_trx AS trx ON trx.trx_mysql_thread_id = requester.PROCESSLIST_ID
            ORDER BY 6 DESC
            LIMIT 200;
            """, row => new BlockingWait("InnoDB · " + row.GetString(4), OptionalThread(row, 0), OptionalThread(row, 1),
                ReadOptionalString(row, 2), row.GetString(3), row.IsDBNull(5) ? null : row.GetDouble(5),
                ReadOptionalString(row, 6), ReadOptionalString(row, 7)), null, "InnoDB row locks", null, token).ConfigureAwait(false);
        var metadata = await ReadDiagnosticAsync("""
            SELECT waiting_pid, blocking_pid, object_schema, object_name, waiting_lock_type, waiting_query_secs,
                LEFT(waiting_query, 4000), LEFT(blocker.PROCESSLIST_INFO, 4000)
            FROM sys.schema_table_lock_waits AS w
            LEFT JOIN performance_schema.threads AS blocker ON blocker.THREAD_ID = w.blocking_thread_id
            ORDER BY waiting_query_secs DESC
            LIMIT 200;
            """, row => new BlockingWait("Metadata · " + row.GetString(4), OptionalThread(row, 0), OptionalThread(row, 1),
                ReadOptionalString(row, 2), row.GetString(3), row.IsDBNull(5) ? null : row.GetDouble(5) * 1000,
                ReadOptionalString(row, 6), ReadOptionalString(row, 7)), null, "Table metadata locks", null, token).ConfigureAwait(false);

        return new DiagnosticResult<BlockingWait>(rowLocks.Rows.Concat(metadata.Rows).OrderByDescending(wait => wait.WaitMs).ToArray(),
            "InnoDB and table metadata locks", string.Join(" ", new[] { rowLocks.Note, metadata.Note }.OfType<string>()));
    }

    public async Task<DiagnosticResult<DeadlockReport>> ReadDeadlocksAsync(CancellationToken token)
    {
        const string source = "InnoDB status";
        const string note = "InnoDB retains the latest deadlock. This tab keeps reports observed during refreshes.";
        var entries = await ReadDiagnosticAsync("SHOW ENGINE INNODB STATUS;",
            row =>
            {
                string status = ReadOptionalString(row, 2) ?? "";
                return status[..Math.Min(status.Length, 256_000)];
            }, null,
            source, note, token).ConfigureAwait(false);
        var report = ExtractDeadlock(entries.Rows.FirstOrDefault());
        return new DiagnosticResult<DeadlockReport>(report is null ? [] : [report], source, entries.Note);
    }

    public async Task<DiagnosticResult<WorkloadQuery>> ReadWorkloadAsync(string? database, CancellationToken token)
    {
        try
        {
            return await ReadWorkloadAsync(database, includeCpu: true, token).ConfigureAwait(false);
        }
        catch (MySqlException exception) when (exception.Number == 1054 && exception.Message.Contains("SUM_CPU_TIME", StringComparison.OrdinalIgnoreCase))
        {
            return await ReadWorkloadAsync(database, includeCpu: false, token).ConfigureAwait(false);
        }
    }

    private Task<DiagnosticResult<WorkloadQuery>> ReadWorkloadAsync(string? database, bool includeCpu, CancellationToken token) =>
        ReadDiagnosticAsync($"""
            SELECT SCHEMA_NAME, DIGEST, LEFT(DIGEST_TEXT, 8000), COUNT_STAR, SUM_TIMER_WAIT, AVG_TIMER_WAIT, SUM_ERRORS,
                {(includeCpu ? "SUM_CPU_TIME" : "0")}, QUANTILE_95, UNIX_TIMESTAMP(FIRST_SEEN), UNIX_TIMESTAMP(LAST_SEEN), MAX_TIMER_WAIT, SUM_ROWS_EXAMINED
            FROM performance_schema.events_statements_summary_by_digest
            WHERE DIGEST IS NOT NULL AND DIGEST_TEXT IS NOT NULL
                AND (?database IS NULL OR CAST(SCHEMA_NAME AS BINARY) = UNHEX(?database))
                AND (QUERY_SAMPLE_TEXT IS NULL OR (QUERY_SAMPLE_TEXT NOT LIKE '/* SQL Workbay Diagnostics */%'
                    AND QUERY_SAMPLE_TEXT NOT LIKE '/* SQL Workbay Query Profiler */%'
                    AND QUERY_SAMPLE_TEXT NOT LIKE '/* OpenSQL Query Profiler */%'))
            ORDER BY SUM_TIMER_WAIT DESC, SCHEMA_NAME, DIGEST
            LIMIT 200;
            """, row => new WorkloadQuery($"{ReadOptionalString(row, 0)}:{row.GetString(1)}", ReadOptionalString(row, 0), row.GetString(2),
                row.GetUInt64(3), row.GetUInt64(4) / 1_000_000_000d, row.GetUInt64(5) / 1_000_000_000d,
                row.GetUInt64(6), CpuMs: row.GetUInt64(7) == 0 ? null : row.GetUInt64(7) / 1_000_000_000d,
                P95Ms: row.GetUInt64(8) == 0 ? null : row.GetUInt64(8) / 1_000_000_000d, FirstSeen: ReadEpoch(row, 9),
                LastSeen: ReadEpoch(row, 10), MaximumMs: row.GetUInt64(11) / 1_000_000_000d, RowsExamined: row.GetUInt64(12)),
            command => command.Parameters.AddWithValue("database", database is null ? null :
                Convert.ToHexString(Encoding.UTF8.GetBytes(database))),
            "Performance Schema statement digests",
            "Totals and approximate p95 cover retained digest data. Observed intervals compare refreshes in this tab. The normalized SQL can contain placeholders.", token);

    private async Task<DiagnosticResult<T>> ReadDiagnosticAsync<T>(string sql, Func<MySqlDataReader, T> read,
        Action<MySqlCommand>? configure, string source, string? note, CancellationToken token)
    {
        try
        {
            var rows = await ReadMetadataAsync(DiagnosticsMarker + sql, configure, read, token).ConfigureAwait(false);
            return new DiagnosticResult<T>(rows, source, note);
        }
        catch (MySqlException exception) when (IsAccessDenied(exception))
        {
            string requirement = source is "InnoDB status" or "InnoDB row locks" ? "PROCESS and read access" : "read access";
            return new DiagnosticResult<T>([], source, $"{source} requires {requirement} to the underlying diagnostics.");
        }
        catch (MySqlException exception) when (exception.Number is 1109 or 1146 or 1356)
        {
            return new DiagnosticResult<T>([], source, $"{source} is unavailable on this server.");
        }
    }

    internal static DeadlockReport? ExtractDeadlock(string? status)
    {
        if (string.IsNullOrEmpty(status))
        {
            return null;
        }
        const string heading = "LATEST DETECTED DEADLOCK";
        const string transactionHeading = "\nTRANSACTIONS\n";
        status = status.ReplaceLineEndings("\n");
        int start = status.IndexOf("\n" + heading + "\n", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }
        start++;
        int end = status.IndexOf(transactionHeading, start + heading.Length, StringComparison.Ordinal);
        string report = (end < 0 ? status[start..] : status[start..end]).TrimEnd('-', '\n', '\r', ' ');
        string? recorded = report.Split('\n').Skip(2).FirstOrDefault();
        return new DeadlockReport(null, recorded is { Length: > 0 } ? recorded : heading, report, "InnoDB status");
    }

    private static long? OptionalThread(MySqlDataReader row, int ordinal) => row.IsDBNull(ordinal) ? null : row.GetInt64(ordinal);

    private static DateTimeOffset? ReadEpoch(MySqlDataReader row, int ordinal) =>
        row.IsDBNull(ordinal) ? null : DateTimeOffset.FromUnixTimeMilliseconds((long)(row.GetDecimal(ordinal) * 1000));
}
