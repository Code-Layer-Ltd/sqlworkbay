using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed class SqlServerProfiler(SqlServerConnectionOptions options)
{
    private const string ApplicationName = SqlServerSession.ApplicationName + " Profiler";
    private const string PreviousApplicationName = "OpenSQLManagementStudio Profiler";
    private const string Marker = "/* SQL Workbay Query Profiler */";
    private const string PreviousMarker = "/* OpenSQL Query Profiler */";
    private const string CaptureName = "SqlWorkbay_RecentStatements";
    private const string PreviousCaptureName = "OpenSQL_RecentStatements";
    private readonly SqlServerCatalog _catalog = new(options);

    public async Task<ProfileSnapshot> ReadAsync(ProfileMode mode, string? database, CancellationToken token)
    {
        string source = mode == ProfileMode.TopStatements ? "Query Store · last 24 hours" : $"Extended Events · {CaptureName}";
        try
        {
            return mode == ProfileMode.TopStatements
                ? await ReadTopAsync(database, source, token).ConfigureAwait(false)
                : await ReadRecentAsync(source, token).ConfigureAwait(false);
        }
        catch (SqlException error) when (error.Number is 229 or 297 or 300 or 916)
        {
            string permission = mode == ProfileMode.TopStatements
                ? "VIEW DATABASE PERFORMANCE STATE on the selected database"
                : "VIEW SERVER PERFORMANCE STATE";
            return new ProfileSnapshot([], source, $"This view requires {permission}.");
        }
    }

    private async Task<ProfileSnapshot> ReadTopAsync(string? database, string source, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(database))
        {
            return new ProfileSnapshot([], source, "Choose a database to read Query Store.");
        }

        source = $"{database} · {source}";
        var state = await _catalog.ReadAsync(database, Marker + " SELECT actual_state_desc FROM sys.database_query_store_options;",
            null, row => row.GetString(0), token, ApplicationName).ConfigureAwait(false);
        if (state.FirstOrDefault() is not ("READ_WRITE" or "READ_ONLY"))
        {
            return new ProfileSnapshot([], source, "Query Store is unavailable or disabled on this database.");
        }
        if (state[0] == "READ_ONLY")
        {
            source += " · capture read-only";
        }

        var rows = await _catalog.ReadAsync(database, Marker + " " + """
            WITH totals AS
            (
                SELECT p.query_id, SUM(r.count_executions) AS executions,
                    SUM(r.avg_duration * r.count_executions) / 1000.0 AS total_ms,
                    SUM(r.avg_cpu_time * r.count_executions) / 1000.0 AS cpu_ms,
                    SUM(r.avg_logical_io_reads * r.count_executions) AS logical_reads,
                    SUM(r.avg_rowcount * r.count_executions) AS returned_rows,
                    SUM(CASE WHEN r.execution_type = 4 THEN r.count_executions ELSE CONVERT(bigint, 0) END) AS errors
                FROM sys.query_store_runtime_stats AS r
                JOIN sys.query_store_plan AS p ON p.plan_id = r.plan_id
                JOIN sys.query_store_runtime_stats_interval AS i ON i.runtime_stats_interval_id = r.runtime_stats_interval_id
                WHERE i.end_time > DATEADD(hour, -24, SYSUTCDATETIME())
                GROUP BY p.query_id
            )
            SELECT TOP (100) totals.query_id, LEFT(t.query_sql_text, 16000), totals.executions,
                totals.total_ms, totals.total_ms / NULLIF(totals.executions, 0), totals.errors,
                totals.cpu_ms, totals.logical_reads, totals.returned_rows
            FROM totals
            JOIN sys.query_store_query AS q ON q.query_id = totals.query_id
            JOIN sys.query_store_query_text AS t ON q.query_text_id = t.query_text_id
            WHERE t.query_sql_text NOT LIKE @inspection AND t.query_sql_text NOT LIKE @previousInspection
                AND t.query_sql_text NOT LIKE N'%/* SQL Workbay Diagnostics */%'
            ORDER BY totals.total_ms DESC, totals.query_id;
            """, command =>
            {
                command.Parameters.Add("@inspection", SqlDbType.NVarChar, 100).Value = Marker + "%";
                command.Parameters.Add("@previousInspection", SqlDbType.NVarChar, 100).Value = PreviousMarker + "%";
            },
            row => new ProfileRow($"query:{row.GetInt64(0)}", database, row.GetString(1), null, (ulong)row.GetInt64(2),
                row.GetDouble(3), row.GetDouble(4), null, ToCounter(row.GetDouble(8)), null, (ulong)row.GetInt64(5),
                CpuMilliseconds: row.GetDouble(6), LogicalReads: ToCounter(row.GetDouble(7))), token, ApplicationName).ConfigureAwait(false);
        return new ProfileSnapshot(rows, source, rows.Count == 0 ? "Query Store has no captured statements in this window." : null);
    }

    private async Task<ProfileSnapshot> ReadRecentAsync(string source, CancellationToken token)
    {
        var targets = await _catalog.ReadAsync("master", Marker + " " + $"""
            SELECT TOP (1) session.name, target.target_data
            FROM sys.dm_xe_sessions AS session
            JOIN sys.dm_xe_session_targets AS target ON session.address = target.event_session_address
            WHERE session.name IN (N'{CaptureName}', N'{PreviousCaptureName}') AND target.target_name = N'ring_buffer'
            ORDER BY CASE WHEN session.name = N'{CaptureName}' THEN 0 ELSE 1 END;
            """, null, row => (Name: row.GetString(0), Xml: row.GetString(1)), token, ApplicationName).ConfigureAwait(false);
        var (name, xml) = targets.FirstOrDefault();
        if (string.IsNullOrEmpty(xml))
        {
            return new ProfileSnapshot([], source, $"Ask your DBA to start the {CaptureName} Extended Events capture.");
        }
        source = $"Extended Events · {name}";

        var root = SqlServerEventXml.ReadRoot(xml);
        if (root is null)
        {
            return new ProfileSnapshot([], source, "The Extended Events target is empty.");
        }
        if (SqlServerEventXml.IsIncomplete(root))
        {
            source += " · events dropped or truncated";
        }
        var events = root.Elements("event").Where(element =>
            (string?)element.Attribute("name") is "sql_statement_completed" or "sp_statement_completed" &&
            Value(element, "action", "client_app_name") is not (ApplicationName or PreviousApplicationName or SqlServerCatalog.DiagnosticsApplication)).ToArray();
        if (events.Length > 0)
        {
            source += $" · oldest retained {(string?)events[0].Attribute("timestamp")}";
        }

        var rows = events.Reverse().Take(100).Select((element, index) =>
        {
            string? time = (string?)element.Attribute("timestamp");
            string statement = Value(element, "data", "statement") ?? Value(element, "action", "sql_text") ?? "";
            ulong? duration = Number(element, "data", "duration");
            return new ProfileRow($"{time}:{index}", Value(element, "action", "database_name"),
                statement.Length > 16000 ? statement[..16000] : statement, Number(element, "action", "session_id"), null,
                duration / 1000.0, null, null, null, Number(element, "data", "row_count"), null,
                CpuMilliseconds: Number(element, "data", "cpu_time") / 1000.0,
                LogicalReads: Number(element, "data", "logical_reads"));
        }).ToArray();
        return new ProfileSnapshot(rows, source, rows.Length == 0 ? "The capture has no completed statements yet." : null);
    }

    private static string? Value(XElement element, string kind, string name) =>
        SqlServerEventXml.Value(element, kind, name);

    private static ulong? Number(XElement element, string kind, string name) =>
        ulong.TryParse(Value(element, kind, name), NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) ? value : null;

    private static ulong ToCounter(double value) => (ulong)Math.Clamp(value, 0, (double)long.MaxValue);
}
