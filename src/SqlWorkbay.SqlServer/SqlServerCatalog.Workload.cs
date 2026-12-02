using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    public async Task<DiagnosticResult<WorkloadQuery>> ReadWorkloadAsync(string? database, int hours, WorkloadRanking ranking,
        CancellationToken token)
    {
        const string source = "SQL Server Query Store";
        ValidateWorkloadWindow(hours);
        if (string.IsNullOrEmpty(database))
        {
            return new DiagnosticResult<WorkloadQuery>([], source, "Choose a database with Query Store enabled.");
        }

        var state = await ReadDiagnosticsAsync(database, "SELECT actual_state_desc FROM sys.database_query_store_options;",
            null, row => row.GetString(0), source, null, token, databaseScoped: true).ConfigureAwait(false);
        if (state.Rows.FirstOrDefault() is not ("READ_WRITE" or "READ_ONLY"))
        {
            return new DiagnosticResult<WorkloadQuery>([], source, state.Note ?? "Query Store is unavailable or disabled on this database.");
        }
        bool regressions = ranking == WorkloadRanking.Regressions;
        string note = $"Uses whole Query Store intervals intersecting the last {hours} hours.";
        if (regressions)
        {
            note += " Regressions compare execution-weighted averages for successful runs with the preceding window.";
        }
        if (state.Rows[0] == "READ_ONLY")
        {
            note += " Query Store capture is read-only.";
        }
        return await ReadDiagnosticsAsync(database, """
            DECLARE @now datetimeoffset = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00');
            DECLARE @boundary datetimeoffset = DATEADD(hour, -@hours, @now);
            /* SQL Workbay Diagnostics */ WITH totals AS
            (
                SELECT p.query_id, CASE WHEN i.end_time > @boundary THEN 1 ELSE 0 END AS current_window,
                    SUM(r.count_executions) AS executions,
                    SUM(r.avg_duration * r.count_executions) / 1000.0 AS total_ms,
                    MAX(CONVERT(float, r.max_duration)) / 1000.0 AS max_ms,
                    SUM(r.avg_cpu_time * r.count_executions) / 1000.0 AS cpu_ms,
                    SUM(r.avg_logical_io_reads * r.count_executions) AS reads,
                    SUM(CASE WHEN r.execution_type = 4 THEN r.count_executions ELSE CONVERT(bigint, 0) END) AS errors,
                    SUM(CASE WHEN r.execution_type = 0 THEN r.avg_duration * r.count_executions ELSE 0 END) /
                        (1000.0 * NULLIF(SUM(CASE WHEN r.execution_type = 0 THEN r.count_executions ELSE CONVERT(bigint, 0) END), 0)) AS successful_avg_ms
                FROM sys.query_store_runtime_stats AS r
                JOIN sys.query_store_plan AS p ON p.plan_id = r.plan_id
                JOIN sys.query_store_runtime_stats_interval AS i ON i.runtime_stats_interval_id = r.runtime_stats_interval_id
                WHERE i.end_time > DATEADD(hour, CASE WHEN @regressions = 1 THEN -@hours ELSE 0 END, @boundary)
                    AND i.start_time <= @now AND r.count_executions > 0
                GROUP BY p.query_id, CASE WHEN i.end_time > @boundary THEN 1 ELSE 0 END
            )
            SELECT TOP (200) cur.query_id, LEFT(t.query_sql_text, 8000), cur.executions, cur.total_ms,
                CASE WHEN @regressions = 1 THEN cur.successful_avg_ms ELSE cur.total_ms / cur.executions END,
                cur.errors, cur.cpu_ms, cur.reads, cur.max_ms, prev.successful_avg_ms
            FROM totals AS cur
            JOIN sys.query_store_query AS q ON q.query_id = cur.query_id
            JOIN sys.query_store_query_text AS t ON q.query_text_id = t.query_text_id
            LEFT JOIN totals AS prev ON prev.query_id = cur.query_id AND prev.current_window = 0
            WHERE cur.current_window = 1
                AND (@regressions = 0 OR (prev.successful_avg_ms > 0 AND cur.successful_avg_ms > prev.successful_avg_ms))
                AND t.query_sql_text NOT LIKE N'%/* SQL Workbay Diagnostics */%'
                AND t.query_sql_text NOT LIKE N'/* SQL Workbay Query Profiler */%'
                AND t.query_sql_text NOT LIKE N'/* OpenSQL Query Profiler */%'
            ORDER BY CASE WHEN @regressions = 1 THEN cur.successful_avg_ms / NULLIF(prev.successful_avg_ms, 0)
                    ELSE cur.total_ms END DESC, cur.query_id;
            """, command =>
            {
                command.Parameters.Add("@hours", SqlDbType.Int).Value = hours;
                command.Parameters.Add("@regressions", SqlDbType.Bit).Value = regressions;
            }, row => new WorkloadQuery(row.GetInt64(0).ToString(CultureInfo.InvariantCulture), database, row.GetString(1),
                (ulong)row.GetInt64(2), row.GetDouble(3), row.GetDouble(4), (ulong)row.GetInt64(5), CpuMs: row.GetDouble(6),
                LogicalReads: row.GetDouble(7), PreviousAverageMs: row.IsDBNull(9) ? null : row.GetDouble(9), MaximumMs: row.GetDouble(8)),
            $"{database} · {source}", note, token, databaseScoped: true).ConfigureAwait(false);
    }

    public async Task<QueryWorkloadDetail> ReadWorkloadDetailAsync(string database, long queryId, int hours, CancellationToken token)
    {
        ValidateWorkloadWindow(hours);
        var intervals = await ReadDiagnosticsAsync(database, """
            SELECT i.start_time, i.end_time, SUM(r.count_executions),
                SUM(r.avg_duration * r.count_executions) / (1000.0 * NULLIF(SUM(r.count_executions), 0)),
                SUM(r.avg_duration * r.count_executions) / 1000.0,
                SUM(CASE WHEN r.execution_type = 4 THEN r.count_executions ELSE CONVERT(bigint, 0) END)
            FROM sys.query_store_runtime_stats AS r
            JOIN sys.query_store_plan AS p ON p.plan_id = r.plan_id
            JOIN sys.query_store_runtime_stats_interval AS i ON i.runtime_stats_interval_id = r.runtime_stats_interval_id
            WHERE p.query_id = @query AND i.end_time > DATEADD(hour, -@hours, SYSUTCDATETIME()) AND r.count_executions > 0
            GROUP BY i.start_time, i.end_time
            ORDER BY i.start_time DESC;
            """, Configure, row => new QueryInterval(row.GetDateTimeOffset(0), row.GetDateTimeOffset(1),
                (ulong)row.GetInt64(2), row.GetDouble(3), row.GetDouble(4), (ulong)row.GetInt64(5)),
            "Query Store runtime intervals", null, token, databaseScoped: true).ConfigureAwait(false);
        var waits = await ReadDiagnosticsAsync(database, """
            SELECT w.wait_category_desc, SUM(CONVERT(float, w.total_query_wait_time_ms)) AS total_ms
            FROM sys.query_store_wait_stats AS w
            JOIN sys.query_store_plan AS p ON p.plan_id = w.plan_id
            JOIN sys.query_store_runtime_stats_interval AS i ON i.runtime_stats_interval_id = w.runtime_stats_interval_id
            WHERE p.query_id = @query AND i.end_time > DATEADD(hour, -@hours, SYSUTCDATETIME())
            GROUP BY w.wait_category_desc
            ORDER BY total_ms DESC;
            """, Configure, row => new QueryWaitCategory(row.GetString(0), row.GetDouble(1)),
            "Query Store wait categories", null, token, databaseScoped: true).ConfigureAwait(false);
        return new QueryWorkloadDetail(intervals.Rows, waits.Rows, intervals.Note ?? waits.Note ??
            (waits.Rows.Count == 0 ? "No query waits were recorded in this window. Query Store wait capture may be disabled." : null));

        void Configure(SqlCommand command)
        {
            command.Parameters.Add("@query", SqlDbType.BigInt).Value = queryId;
            command.Parameters.Add("@hours", SqlDbType.Int).Value = hours;
        }
    }

    private static void ValidateWorkloadWindow(int hours)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(hours, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(hours, 168);
    }
}
