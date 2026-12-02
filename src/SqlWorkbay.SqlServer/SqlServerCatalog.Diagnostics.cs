using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    private const string DiagnosticsMarker = "/* SQL Workbay Diagnostics */ ";
    internal const string DiagnosticsApplication = SqlServerSession.ApplicationName + " Diagnostics";
    private const string ServerPermission = "VIEW SERVER PERFORMANCE STATE";
    private const string DatabasePermission = "VIEW DATABASE PERFORMANCE STATE on the selected database";

    public async Task<ServerHealth> ReadServerHealthAsync(CancellationToken token)
    {
        const string source = "SQL Server dynamic management views";
        var readings = await ReadDiagnosticsAsync("master", """
            SELECT (info.ms_ticks - info.sqlserver_start_time_ms_ticks) / 1000.0, info.cpu_count,
                mem.physical_memory_in_use_kb, mem.process_physical_memory_low, mem.process_virtual_memory_low,
                (SELECT COUNT_BIG(*) FROM sys.dm_exec_sessions WHERE is_user_process = 1 AND session_id <> @@SPID),
                (SELECT COUNT_BIG(*) FROM sys.dm_exec_requests AS r JOIN sys.dm_exec_sessions AS s ON s.session_id = r.session_id
                 WHERE s.is_user_process = 1 AND r.session_id <> @@SPID),
                (SELECT COUNT_BIG(*) FROM sys.dm_exec_requests WHERE blocking_session_id <> 0),
                (SELECT SUM(CONVERT(bigint, runnable_tasks_count)) FROM sys.dm_os_schedulers WHERE status = 'VISIBLE ONLINE'),
                (SELECT MAX(cntr_value) FROM sys.dm_os_performance_counters
                 WHERE RTRIM(counter_name) = N'Batch Requests/sec' AND RTRIM(object_name) LIKE N'%:SQL Statistics'),
                io.read_bytes, io.write_bytes, io.stall_ms
            FROM sys.dm_os_sys_info AS info
            CROSS JOIN sys.dm_os_process_memory AS mem
            CROSS APPLY (
                SELECT SUM(num_of_bytes_read), SUM(num_of_bytes_written), SUM(io_stall)
                FROM sys.dm_io_virtual_file_stats(NULL, NULL)
            ) AS io(read_bytes, write_bytes, stall_ms);
            """, null, row =>
            {
                double uptime = (double)row.GetDecimal(0);
                var metrics = new List<HealthMetric>
                {
                    new("Uptime", uptime, "s"),
                    new("Logical processors", row.GetInt32(1), "processors"),
                    new("SQL Server process memory", row.GetInt64(2) / 1024d, "MiB"),
                    new("Physical memory low", row.GetBoolean(3) ? 1 : 0, "flag"),
                    new("Virtual memory low", row.GetBoolean(4) ? 1 : 0, "flag"),
                    new("User sessions", row.GetInt64(5), "sessions"),
                    new("Active user requests", row.GetInt64(6), "requests"),
                    new("Blocked requests", row.GetInt64(7), "requests")
                };
                Add("Runnable tasks", 8, "tasks");
                Add("Database-file bytes read", 10, "bytes");
                Add("Database-file bytes written", 11, "bytes");
                Add("Database-file I/O stall time", 12, "ms");
                return new ServerHealth(DateTimeOffset.UtcNow, uptime, row.IsDBNull(9) ? null : row.GetInt64(9),
                    "Batches / sec", metrics, source, "Database-file I/O totals reflect the files currently visible to the instance.");

                void Add(string name, int ordinal, string unit)
                {
                    if (!row.IsDBNull(ordinal))
                    {
                        metrics.Add(new HealthMetric(name, row.GetInt64(ordinal), unit));
                    }
                }
            }, source, null, token).ConfigureAwait(false);
        return readings.Rows.FirstOrDefault() ?? new ServerHealth(DateTimeOffset.UtcNow, null, null, "Batches / sec", [],
            readings.Source, readings.Note ?? "SQL Server returned no health counters.");
    }

    public Task<DiagnosticResult<ServerWait>> ReadServerWaitsAsync(CancellationToken token) =>
        ReadDiagnosticsAsync("master", """
            SELECT wait_type, waiting_tasks_count, wait_time_ms, signal_wait_time_ms
            FROM sys.dm_os_wait_stats
            WHERE waiting_tasks_count > 0
                AND wait_type NOT IN ('SLEEP_TASK', 'SLEEP_SYSTEMTASK', 'LAZYWRITER_SLEEP', 'XE_TIMER_EVENT',
                    'XE_DISPATCHER_WAIT', 'WAITFOR', 'DIRTY_PAGE_POLL', 'REQUEST_FOR_DEADLOCK_SEARCH',
                    'LOGMGR_QUEUE', 'CHECKPOINT_QUEUE', 'SQLTRACE_BUFFER_FLUSH', 'BROKER_TASK_STOP', 'BROKER_TO_FLUSH')
            ORDER BY wait_time_ms DESC, wait_type;
            """, null, row => new ServerWait(row.GetString(0), (ulong)row.GetInt64(1), row.GetInt64(2), row.GetInt64(3)),
            "SQL Server wait statistics",
            "Totals cover completed waits since startup or the last reset. Common idle and timer waits are filtered.", token);

    public Task<DiagnosticResult<BlockingWait>> ReadBlockingAsync(CancellationToken token) =>
        ReadDiagnosticsAsync("master", """
            SELECT COALESCE(r.wait_type, N'Blocked request'), CONVERT(bigint, r.session_id), CONVERT(bigint, r.blocking_session_id),
                DB_NAME(r.database_id), r.wait_resource, r.wait_time,
                LEFT(waiter.text, 4000), LEFT(blocker.text, 4000)
            FROM sys.dm_exec_requests AS r
            JOIN sys.dm_exec_sessions AS s ON s.session_id = r.session_id
            OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) AS waiter
            OUTER APPLY (
                SELECT TOP (1) active.sql_handle FROM sys.dm_exec_requests AS active
                WHERE active.session_id = r.blocking_session_id ORDER BY active.request_id
            ) AS current_blocker
            OUTER APPLY (
                SELECT TOP (1) c.most_recent_sql_handle FROM sys.dm_exec_connections AS c
                WHERE c.session_id = r.blocking_session_id ORDER BY c.last_read DESC, c.connection_id
            ) AS last_blocker
            OUTER APPLY sys.dm_exec_sql_text(COALESCE(current_blocker.sql_handle, last_blocker.most_recent_sql_handle)) AS blocker
            WHERE r.blocking_session_id <> 0 AND s.is_user_process = 1 AND r.session_id <> @@SPID
            ORDER BY r.wait_time DESC, r.session_id, r.request_id
            OFFSET 0 ROWS FETCH NEXT 200 ROWS ONLY;
            """, null, row => new BlockingWait(row.GetString(0), row.GetInt64(1), row.GetInt64(2), OptionalString(row, 3),
                OptionalString(row, 4) ?? "", row.GetInt32(5), OptionalString(row, 6), OptionalString(row, 7)),
            "SQL Server blocked requests",
            "Each row links a waiting request to its blocker. A negative blocker ID identifies a special SQL Server wait owner.", token);

    private async Task<DiagnosticResult<T>> ReadDiagnosticsAsync<T>(string database, string sql, Action<SqlCommand>? configure,
        Func<SqlDataReader, T> read, string source, string? note, CancellationToken token, bool databaseScoped = false)
    {
        try
        {
            var rows = await ReadAsync(database, DiagnosticsMarker + sql, configure, read, token, DiagnosticsApplication).ConfigureAwait(false);
            return new DiagnosticResult<T>(rows, source, note);
        }
        catch (SqlException error) when (IsDiagnosticPermissionError(error))
        {
            return new DiagnosticResult<T>([], source,
                $"This view requires {(databaseScoped ? DatabasePermission : ServerPermission)}.");
        }
    }

    private static bool IsDiagnosticPermissionError(SqlException error) => error.Number is 229 or 297 or 300 or 916;
}
