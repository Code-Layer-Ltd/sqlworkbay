using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed class SqlServerProfiler(SqlServerConnectionOptions Options)
{
    private const string ApplicationName = SqlServerSession.ApplicationName + " Profiler";
    private const string PreviousApplicationName = "OpenSQLManagementStudio Profiler";
    private const string Marker = "/* SQL Workbay Query Profiler */";
    private const string PreviousMarker = "/* OpenSQL Query Profiler */";
    private const string CaptureName = "SqlWorkbay_RecentStatements";
    private const string PreviousCaptureName = "OpenSQL_RecentStatements";
    private readonly SqlServerCatalog Catalog = new(Options);

    public async Task<ProfileSnapshot> ReadAsync(ProfileMode Mode, string? Database, CancellationToken Token)
    {
        string Source = Mode == ProfileMode.TopStatements ? "Query Store · last 24 hours" : $"Extended Events · {CaptureName}";
        try
        {
            return Mode == ProfileMode.TopStatements
                ? await ReadTopAsync(Database, Source, Token).ConfigureAwait(false)
                : await ReadRecentAsync(Source, Token).ConfigureAwait(false);
        }
        catch (SqlException Error) when (Error.Number is 229 or 297 or 300 or 916)
        {
            string Permission = Mode == ProfileMode.TopStatements
                ? "VIEW DATABASE PERFORMANCE STATE on the selected database"
                : "VIEW SERVER PERFORMANCE STATE";
            return new ProfileSnapshot([], Source, $"This view requires {Permission}.");
        }
    }

    private async Task<ProfileSnapshot> ReadTopAsync(string? Database, string Source, CancellationToken Token)
    {
        if (string.IsNullOrWhiteSpace(Database))
        {
            return new ProfileSnapshot([], Source, "Choose a database to read Query Store.");
        }

        Source = $"{Database} · {Source}";
        var State = await Catalog.ReadAsync(Database, Marker + " SELECT actual_state_desc FROM sys.database_query_store_options;",
            null, Row => Row.GetString(0), Token, ApplicationName).ConfigureAwait(false);
        if (State is not ["READ_WRITE" or "READ_ONLY", ..])
        {
            return new ProfileSnapshot([], Source, "Query Store is unavailable or disabled on this database.");
        }
        if (State[0] == "READ_ONLY")
        {
            Source += " · capture read-only";
        }

        var Rows = await Catalog.ReadAsync(Database, Marker + " " + """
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
            """, Command =>
            {
                Command.Parameters.Add("@inspection", SqlDbType.NVarChar, 100).Value = Marker + "%";
                Command.Parameters.Add("@previousInspection", SqlDbType.NVarChar, 100).Value = PreviousMarker + "%";
            },
            Row => new ProfileRow($"query:{Row.GetInt64(0)}", Database, Row.GetString(1), null, (ulong)Row.GetInt64(2),
                Row.GetDouble(3), Row.GetDouble(4), null, ToCounter(Row.GetDouble(8)), null, (ulong)Row.GetInt64(5),
                CpuMilliseconds: Row.GetDouble(6), LogicalReads: ToCounter(Row.GetDouble(7))), Token, ApplicationName).ConfigureAwait(false);
        return new ProfileSnapshot(Rows, Source, Rows.Count == 0 ? "Query Store has no captured statements in this window." : null);
    }

    private async Task<ProfileSnapshot> ReadRecentAsync(string Source, CancellationToken Token)
    {
        var Targets = await Catalog.ReadAsync("master", Marker + " " + $"""
            SELECT TOP (1) session.name, target.target_data
            FROM sys.dm_xe_sessions AS session
            JOIN sys.dm_xe_session_targets AS target ON session.address = target.event_session_address
            WHERE session.name IN (N'{CaptureName}', N'{PreviousCaptureName}') AND target.target_name = N'ring_buffer'
            ORDER BY CASE WHEN session.name = N'{CaptureName}' THEN 0 ELSE 1 END;
            """, null, Row => (Name: Row.GetString(0), Xml: Row.GetString(1)), Token, ApplicationName).ConfigureAwait(false);
        if (Targets is not [(var Name, var Xml), ..] || string.IsNullOrEmpty(Xml))
        {
            return new ProfileSnapshot([], Source, $"Ask your DBA to start the {CaptureName} Extended Events capture.");
        }
        Source = $"Extended Events · {Name}";

        var Root = SqlServerEventXml.ReadRoot(Xml);
        if (Root is null)
        {
            return new ProfileSnapshot([], Source, "The Extended Events target is empty.");
        }
        if (SqlServerEventXml.IsIncomplete(Root))
        {
            Source += " · events dropped or truncated";
        }
        var Events = Root.Elements("event").Where(Element =>
            (string?)Element.Attribute("name") is "sql_statement_completed" or "sp_statement_completed" &&
            Value(Element, "action", "client_app_name") is not (ApplicationName or PreviousApplicationName or SqlServerCatalog.DiagnosticsApplication)).ToArray();
        if (Events.Length > 0)
        {
            Source += $" · oldest retained {(string?)Events[0].Attribute("timestamp")}";
        }

        var Rows = Events.Reverse().Take(100).Select((Element, Index) =>
        {
            string? Time = (string?)Element.Attribute("timestamp");
            string Statement = Value(Element, "data", "statement") ?? Value(Element, "action", "sql_text") ?? "";
            ulong? Duration = Number(Element, "data", "duration");
            return new ProfileRow($"{Time}:{Index}", Value(Element, "action", "database_name"),
                Statement.Length > 16000 ? Statement[..16000] : Statement, Number(Element, "action", "session_id"), null,
                Duration / 1000.0, null, null, null, Number(Element, "data", "row_count"), null,
                CpuMilliseconds: Number(Element, "data", "cpu_time") / 1000.0,
                LogicalReads: Number(Element, "data", "logical_reads"));
        }).ToArray();
        return new ProfileSnapshot(Rows, Source, Rows.Length == 0 ? "The capture has no completed statements yet." : null);
    }

    private static string? Value(XElement Element, string Kind, string Name) =>
        SqlServerEventXml.Value(Element, Kind, Name);

    private static ulong? Number(XElement Element, string Kind, string Name) =>
        ulong.TryParse(Value(Element, Kind, Name), NumberStyles.None, CultureInfo.InvariantCulture, out ulong ValueValue) ? ValueValue : null;

    private static ulong ToCounter(double Value) => (ulong)Math.Clamp(Value, 0, long.MaxValue);
}
