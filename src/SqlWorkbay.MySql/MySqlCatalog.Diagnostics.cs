using System.Globalization;
using System.Text;
using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog
{
    internal const string DiagnosticsMarker = "/* SQL Workbay Diagnostics */ ";

    public async Task<ServerHealth> ReadServerHealthAsync(CancellationToken Token)
    {
        var Status = await ReadMetadataAsync("""
            /* SQL Workbay Diagnostics */ SHOW GLOBAL STATUS WHERE Variable_name IN
            ('Uptime', 'Threads_connected', 'Threads_running', 'Max_used_connections', 'Questions', 'Aborted_connects',
             'Bytes_received', 'Bytes_sent', 'Innodb_buffer_pool_reads', 'Innodb_buffer_pool_read_requests',
             'Innodb_row_lock_current_waits', 'Innodb_deadlocks');
            """, null, Row => (Name: Row.GetString(0), Text: Row.GetString(1)), Token).ConfigureAwait(false);
        var Counts = Status.Where(Item => long.TryParse(Item.Text, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .ToDictionary(Item => Item.Name, Item => long.Parse(Item.Text, CultureInfo.InvariantCulture), StringComparer.OrdinalIgnoreCase);
        long? Read(string Name) => Counts.TryGetValue(Name, out long Value) ? Value : null;

        var Metrics = new List<HealthMetric>();
        Add("Uptime", Read("Uptime"), "s");
        Add("Connected threads", Read("Threads_connected"), "threads");
        Add("Running threads", Read("Threads_running"), "threads");
        Add("Peak connections", Read("Max_used_connections"), "connections");
        Add("Aborted connections", Read("Aborted_connects"), "connections");
        Add("Bytes received", Read("Bytes_received"), "bytes");
        Add("Bytes sent", Read("Bytes_sent"), "bytes");
        Add("Waiting InnoDB row locks", Read("Innodb_row_lock_current_waits"), "locks");
        Add("InnoDB deadlocks", Read("Innodb_deadlocks"), "deadlocks");
        if (Read("Innodb_buffer_pool_read_requests") is > 0 and var Requests &&
            Read("Innodb_buffer_pool_reads") is { } Reads)
        {
            Add("InnoDB buffer pool hit ratio", Math.Clamp(100d * (1 - ((double)Reads / Requests)), 0, 100), "%");
        }

        return new ServerHealth(DateTimeOffset.UtcNow, Read("Uptime"), Read("Questions"), "Statements / sec", Metrics,
            "MySQL global status", "Global counters include diagnostic queries and can reset.");

        void Add(string Name, double? Value, string Unit)
        {
            if (Value is { } Measured)
            {
                Metrics.Add(new HealthMetric(Name, Measured, Unit));
            }
        }
    }

    public Task<DiagnosticResult<ServerWait>> ReadServerWaitsAsync(CancellationToken Token) =>
        ReadDiagnosticAsync("""
            SELECT EVENT_NAME, COUNT_STAR, SUM_TIMER_WAIT
            FROM performance_schema.events_waits_summary_global_by_event_name
            WHERE COUNT_STAR > 0 AND EVENT_NAME <> 'idle'
            ORDER BY SUM_TIMER_WAIT DESC, EVENT_NAME
            LIMIT 2000;
            """, Row => new ServerWait(Row.GetString(0), Row.GetUInt64(1), Row.GetUInt64(2) / 1_000_000_000d), null,
            "Performance Schema wait summaries",
            "Totals cover instrumented waits since startup or the last reset. Disabled instrumentation can leave this list empty.", Token);

    public async Task<DiagnosticResult<BlockingWait>> ReadBlockingAsync(CancellationToken Token)
    {
        var RowLocks = await ReadDiagnosticAsync("""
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
            """, Row => new BlockingWait("InnoDB · " + Row.GetString(4), OptionalThread(Row, 0), OptionalThread(Row, 1),
                ReadOptionalString(Row, 2), Row.GetString(3), Row.IsDBNull(5) ? null : Row.GetDouble(5),
                ReadOptionalString(Row, 6), ReadOptionalString(Row, 7)), null, "InnoDB row locks", null, Token).ConfigureAwait(false);
        var Metadata = await ReadDiagnosticAsync("""
            SELECT waiting_pid, blocking_pid, object_schema, object_name, waiting_lock_type, waiting_query_secs,
                LEFT(waiting_query, 4000), LEFT(blocker.PROCESSLIST_INFO, 4000)
            FROM sys.schema_table_lock_waits AS w
            LEFT JOIN performance_schema.threads AS blocker ON blocker.THREAD_ID = w.blocking_thread_id
            ORDER BY waiting_query_secs DESC
            LIMIT 200;
            """, Row => new BlockingWait("Metadata · " + Row.GetString(4), OptionalThread(Row, 0), OptionalThread(Row, 1),
                ReadOptionalString(Row, 2), Row.GetString(3), Row.IsDBNull(5) ? null : Row.GetDouble(5) * 1000,
                ReadOptionalString(Row, 6), ReadOptionalString(Row, 7)), null, "Table metadata locks", null, Token).ConfigureAwait(false);

        return new DiagnosticResult<BlockingWait>(RowLocks.Rows.Concat(Metadata.Rows).OrderByDescending(Wait => Wait.WaitMs).ToArray(),
            "InnoDB and table metadata locks", string.Join(" ", new[] { RowLocks.Note, Metadata.Note }.OfType<string>()));
    }

    public async Task<DiagnosticResult<DeadlockReport>> ReadDeadlocksAsync(CancellationToken Token)
    {
        const string Source = "InnoDB status";
        const string Note = "InnoDB retains the latest deadlock. This tab keeps reports observed during refreshes.";
        var Entries = await ReadDiagnosticAsync("SHOW ENGINE INNODB STATUS;",
            Row =>
            {
                string Status = ReadOptionalString(Row, 2) ?? "";
                return Status[..Math.Min(Status.Length, 256_000)];
            }, null,
            Source, Note, Token).ConfigureAwait(false);
        var Report = Entries.Rows.Count > 0 ? ExtractDeadlock(Entries.Rows[0]) : null;
        return new DiagnosticResult<DeadlockReport>(Report is null ? [] : [Report], Source, Entries.Note);
    }

    public async Task<DiagnosticResult<WorkloadQuery>> ReadWorkloadAsync(string? Database, CancellationToken Token)
    {
        try
        {
            return await ReadWorkloadAsync(Database, IncludeCpu: true, Token).ConfigureAwait(false);
        }
        catch (MySqlException Exception) when (Exception.Number == 1054 && Exception.Message.Contains("SUM_CPU_TIME", StringComparison.OrdinalIgnoreCase))
        {
            return await ReadWorkloadAsync(Database, IncludeCpu: false, Token).ConfigureAwait(false);
        }
    }

    private Task<DiagnosticResult<WorkloadQuery>> ReadWorkloadAsync(string? Database, bool IncludeCpu, CancellationToken Token) =>
        ReadDiagnosticAsync($"""
            SELECT SCHEMA_NAME, DIGEST, LEFT(DIGEST_TEXT, 8000), COUNT_STAR, SUM_TIMER_WAIT, AVG_TIMER_WAIT, SUM_ERRORS,
                {(IncludeCpu ? "SUM_CPU_TIME" : "0")}, QUANTILE_95, UNIX_TIMESTAMP(FIRST_SEEN), UNIX_TIMESTAMP(LAST_SEEN), MAX_TIMER_WAIT, SUM_ROWS_EXAMINED
            FROM performance_schema.events_statements_summary_by_digest
            WHERE DIGEST IS NOT NULL AND DIGEST_TEXT IS NOT NULL
                AND (?database IS NULL OR CAST(SCHEMA_NAME AS BINARY) = UNHEX(?database))
                AND (QUERY_SAMPLE_TEXT IS NULL OR (QUERY_SAMPLE_TEXT NOT LIKE '/* SQL Workbay Diagnostics */%'
                    AND QUERY_SAMPLE_TEXT NOT LIKE '/* SQL Workbay Query Profiler */%'
                    AND QUERY_SAMPLE_TEXT NOT LIKE '/* OpenSQL Query Profiler */%'))
            ORDER BY SUM_TIMER_WAIT DESC, SCHEMA_NAME, DIGEST
            LIMIT 200;
            """, Row => new WorkloadQuery($"{ReadOptionalString(Row, 0)}:{Row.GetString(1)}", ReadOptionalString(Row, 0), Row.GetString(2),
                Row.GetUInt64(3), Row.GetUInt64(4) / 1_000_000_000d, Row.GetUInt64(5) / 1_000_000_000d,
                Row.GetUInt64(6), CpuMs: Row.GetUInt64(7) == 0 ? null : Row.GetUInt64(7) / 1_000_000_000d,
                P95Ms: Row.GetUInt64(8) == 0 ? null : Row.GetUInt64(8) / 1_000_000_000d, FirstSeen: ReadEpoch(Row, 9),
                LastSeen: ReadEpoch(Row, 10), MaximumMs: Row.GetUInt64(11) / 1_000_000_000d, RowsExamined: Row.GetUInt64(12)),
            Command => Command.Parameters.AddWithValue("database", Database is null ? null :
                Convert.ToHexString(Encoding.UTF8.GetBytes(Database))),
            "Performance Schema statement digests",
            "Totals and approximate p95 cover retained digest data. Observed intervals compare refreshes in this tab. The normalized SQL can contain placeholders.", Token);

    private async Task<DiagnosticResult<T>> ReadDiagnosticAsync<T>(string Sql, Func<MySqlDataReader, T> Read,
        Action<MySqlCommand>? Configure, string Source, string? Note, CancellationToken Token)
    {
        try
        {
            var Rows = await ReadMetadataAsync(DiagnosticsMarker + Sql, Configure, Read, Token).ConfigureAwait(false);
            return new DiagnosticResult<T>(Rows, Source, Note);
        }
        catch (MySqlException Exception) when (IsAccessDenied(Exception))
        {
            string Requirement = Source is "InnoDB status" or "InnoDB row locks" ? "PROCESS and read access" : "read access";
            return new DiagnosticResult<T>([], Source, $"{Source} requires {Requirement} to the underlying diagnostics.");
        }
        catch (MySqlException Exception) when (Exception.Number is 1109 or 1146 or 1356)
        {
            return new DiagnosticResult<T>([], Source, $"{Source} is unavailable on this server.");
        }
    }

    internal static DeadlockReport? ExtractDeadlock(string? Status)
    {
        if (string.IsNullOrEmpty(Status))
        {
            return null;
        }
        const string Heading = "LATEST DETECTED DEADLOCK";
        const string TransactionHeading = "\nTRANSACTIONS\n";
        Status = Status.ReplaceLineEndings("\n");
        int Start = Status.IndexOf("\n" + Heading + "\n", StringComparison.Ordinal);
        if (Start < 0)
        {
            return null;
        }
        Start++;
        int End = Status.IndexOf(TransactionHeading, Start + Heading.Length, StringComparison.Ordinal);
        string Report = (End < 0 ? Status[Start..] : Status[Start..End]).TrimEnd('-', '\n', '\r', ' ');
        string? Recorded = Report.Split('\n').Skip(2).FirstOrDefault();
        return new DeadlockReport(null, Recorded is { Length: > 0 } ? Recorded : Heading, Report, "InnoDB status");
    }

    private static long? OptionalThread(MySqlDataReader Row, int Ordinal) => Row.IsDBNull(Ordinal) ? null : Row.GetInt64(Ordinal);

    private static DateTimeOffset? ReadEpoch(MySqlDataReader Row, int Ordinal) =>
        Row.IsDBNull(Ordinal) ? null : DateTimeOffset.FromUnixTimeMilliseconds((long)(Row.GetDecimal(Ordinal) * 1000));
}
