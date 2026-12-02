using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    public async Task<DiagnosticResult<WorkloadQuery>> ReadWorkloadAsync(string? Database, int Hours, WorkloadRanking Ranking,
        CancellationToken Token)
    {
        const string Source = "SQL Server Query Store";
        ValidateWorkloadWindow(Hours);
        if (string.IsNullOrEmpty(Database))
        {
            return new DiagnosticResult<WorkloadQuery>([], Source, "Choose a database with Query Store enabled.");
        }

        var State = await ReadDiagnosticsAsync(Database, "SELECT actual_state_desc FROM sys.database_query_store_options;",
            null, Row => Row.GetString(0), Source, null, Token, DatabaseScoped: true).ConfigureAwait(false);
        if (State.Rows is not ["READ_WRITE" or "READ_ONLY", ..])
        {
            return new DiagnosticResult<WorkloadQuery>([], Source, State.Note ?? "Query Store is unavailable or disabled on this database.");
        }
        bool Regressions = Ranking == WorkloadRanking.Regressions;
        string Note = $"Uses whole Query Store intervals intersecting the last {Hours} hours.";
        if (Regressions)
        {
            Note += " Regressions compare execution-weighted averages for successful runs with the preceding window.";
        }
        if (State.Rows[0] == "READ_ONLY")
        {
            Note += " Query Store capture is read-only.";
        }
        return await ReadDiagnosticsAsync(Database, """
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
            """, Command =>
            {
                Command.Parameters.Add("@hours", SqlDbType.Int).Value = Hours;
                Command.Parameters.Add("@regressions", SqlDbType.Bit).Value = Regressions;
            }, Row => new WorkloadQuery(Row.GetInt64(0).ToString(CultureInfo.InvariantCulture), Database, Row.GetString(1),
                (ulong)Row.GetInt64(2), Row.GetDouble(3), Row.GetDouble(4), (ulong)Row.GetInt64(5), CpuMs: Row.GetDouble(6),
                LogicalReads: Row.GetDouble(7), PreviousAverageMs: Row.IsDBNull(9) ? null : Row.GetDouble(9), MaximumMs: Row.GetDouble(8)),
            $"{Database} · {Source}", Note, Token, DatabaseScoped: true).ConfigureAwait(false);
    }

    public async Task<QueryWorkloadDetail> ReadWorkloadDetailAsync(string Database, long QueryId, int Hours, CancellationToken Token)
    {
        ValidateWorkloadWindow(Hours);
        var Intervals = await ReadDiagnosticsAsync(Database, """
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
            """, Configure, Row => new QueryInterval(Row.GetDateTimeOffset(0), Row.GetDateTimeOffset(1),
                (ulong)Row.GetInt64(2), Row.GetDouble(3), Row.GetDouble(4), (ulong)Row.GetInt64(5)),
            "Query Store runtime intervals", null, Token, DatabaseScoped: true).ConfigureAwait(false);
        var Waits = await ReadDiagnosticsAsync(Database, """
            SELECT w.wait_category_desc, SUM(CONVERT(float, w.total_query_wait_time_ms)) AS total_ms
            FROM sys.query_store_wait_stats AS w
            JOIN sys.query_store_plan AS p ON p.plan_id = w.plan_id
            JOIN sys.query_store_runtime_stats_interval AS i ON i.runtime_stats_interval_id = w.runtime_stats_interval_id
            WHERE p.query_id = @query AND i.end_time > DATEADD(hour, -@hours, SYSUTCDATETIME())
            GROUP BY w.wait_category_desc
            ORDER BY total_ms DESC;
            """, Configure, Row => new QueryWaitCategory(Row.GetString(0), Row.GetDouble(1)),
            "Query Store wait categories", null, Token, DatabaseScoped: true).ConfigureAwait(false);
        return new QueryWorkloadDetail(Intervals.Rows, Waits.Rows, Intervals.Note ?? Waits.Note ??
            (Waits.Rows.Count == 0 ? "No query waits were recorded in this window. Query Store wait capture may be disabled." : null));

        void Configure(SqlCommand Command)
        {
            Command.Parameters.Add("@query", SqlDbType.BigInt).Value = QueryId;
            Command.Parameters.Add("@hours", SqlDbType.Int).Value = Hours;
        }
    }

    private static void ValidateWorkloadWindow(int Hours)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Hours, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Hours, 168);
    }
}
