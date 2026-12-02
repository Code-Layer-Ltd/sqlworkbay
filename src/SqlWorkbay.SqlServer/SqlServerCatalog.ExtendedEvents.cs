using System.Data;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    private const string SystemHealthSession = "system_health";
    private const string DeadlockEventName = "xml_deadlock_report";

    public Task<DiagnosticResult<DiagnosticEventSession>> ListEventSessionsAsync(CancellationToken token) =>
        ReadDiagnosticsAsync("master", """
            SELECT s.name, COALESCE(t.targets, N'')
            FROM sys.dm_xe_sessions AS s
            OUTER APPLY (
                SELECT STRING_AGG(CONVERT(nvarchar(max), target_name), N', ') AS targets
                FROM sys.dm_xe_session_targets WHERE event_session_address = s.address
            ) AS t
            ORDER BY s.name;
            """, null, row => new DiagnosticEventSession(row.GetString(0), row.GetString(1)), "Active Extended Events sessions",
            "Choose a session to read its retained ring buffer or local event file.", token);

    public async Task<DiagnosticResult<DiagnosticEvent>> ReadSessionEventsAsync(string session, CancellationToken token)
    {
        var events = await ReadEventPayloadsAsync(session, eventName: null, token).ConfigureAwait(false);
        var rows = events.Rows.Where(item => SqlServerEventXml.Value(item, "action", "client_app_name") != DiagnosticsApplication &&
                SqlServerEventXml.Value(item, "data", "statement")?.StartsWith(DiagnosticsMarker, StringComparison.Ordinal) != true)
            .Select(item => new DiagnosticEvent(ReadEventTime(item), (string?)item.Attribute("name") ?? "(unnamed event)",
                ReadEventSession(item), SqlServerEventXml.Value(item, "action", "database_name") ??
                    SqlServerEventXml.Value(item, "data", "database_name"),
                SqlServerEventXml.Value(item, "data", "message") ?? SqlServerEventXml.Value(item, "data", "statement") ??
                    SqlServerEventXml.Value(item, "data", "batch_text") ?? SqlServerEventXml.Value(item, "action", "sql_text"),
                LimitEventText(item.ToString())))
            .ToArray();
        return new DiagnosticResult<DiagnosticEvent>(rows, events.Source, events.Note);
    }

    public async Task<DiagnosticResult<DeadlockReport>> ReadDeadlocksAsync(CancellationToken token, string session = SystemHealthSession)
    {
        var events = await ReadEventPayloadsAsync(session, DeadlockEventName, token).ConfigureAwait(false);
        var reports = events.Rows.Select(item => ReadDeadlock(item, events.Source)).OfType<DeadlockReport>()
            .DistinctBy(report => (report.Timestamp, report.Detail)).ToArray();
        return new DiagnosticResult<DeadlockReport>(reports, events.Source, events.Note);
    }

    private async Task<DiagnosticResult<XElement>> ReadEventPayloadsAsync(string session, string? eventName, CancellationToken token)
    {
        string source = $"Extended Events · {session}";
        var targets = await ReadDiagnosticsAsync("master", """
            SELECT t.target_name, t.target_data
            FROM sys.dm_xe_sessions AS s JOIN sys.dm_xe_session_targets AS t ON s.address = t.event_session_address
            WHERE s.name = @session AND t.target_name IN ('ring_buffer', 'event_file');
            """, command => command.Parameters.Add("@session", SqlDbType.NVarChar, 128).Value = session,
            row => (Name: row.GetString(0), Xml: OptionalString(row, 1)), source, null, token).ConfigureAwait(false);
        if (targets.Rows.Count == 0)
        {
            return new DiagnosticResult<XElement>([], source,
                targets.Note ?? "This session is inactive or has no readable ring-buffer or event-file target.");
        }

        var (_, ringXml) = targets.Rows.FirstOrDefault(target => target.Name == "ring_buffer");
        var (_, fileXml) = targets.Rows.FirstOrDefault(target => target.Name == "event_file");
        var ring = TryReadEventXml(ringXml);
        IReadOnlyList<XElement>? fileEvents = null;
        const string fileNote = "Event files show the latest retained records. Payloads over 512 KiB are omitted.";
        string? fileError = null;
        if (eventName == DeadlockEventName || ring is null)
        {
            var fileRoot = TryReadEventXml(fileXml);
            string? path = ReadLocalEventPath((string?)fileRoot?.Descendants("File").FirstOrDefault()?.Attribute("name"),
                systemHealthRollover: session == SystemHealthSession && eventName == DeadlockEventName);
            if (path is not null)
            {
                try
                {
                    // SQL Server 2022 returned no rows with a parameterized event filter combined with a time filter.
                    string filter = eventName == DeadlockEventName ? "WHERE object_name = N'xml_deadlock_report'" : "";
                    var file = await ReadDiagnosticsAsync("master", $"""
                        SELECT TOP (200) CASE WHEN DATALENGTH(event_data) <= 524288 THEN CONVERT(nvarchar(max), event_data) END
                        FROM sys.fn_xe_file_target_read_file(@path, NULL, NULL, NULL)
                        {filter}
                        ORDER BY timestamp_utc DESC, file_name DESC, file_offset DESC;
                        """, command => command.Parameters.Add("@path", SqlDbType.NVarChar, 4000).Value = path,
                        row => TryReadEventXml(OptionalString(row, 0)), $"{source} event file", null, token).ConfigureAwait(false);
                    if (file.Note is null)
                    {
                        fileEvents = file.Rows.OfType<XElement>().ToArray();
                    }
                    fileError = file.Note;
                }
                catch (SqlException) when (!token.IsCancellationRequested)
                {
                    fileError = "SQL Server could not read the event file.";
                }
            }
            else if (fileXml is not null)
            {
                fileError = "The event file target has no readable local path.";
            }
        }

        if (ring is null)
        {
            if (fileEvents is not null)
            {
                return new DiagnosticResult<XElement>(fileEvents, $"{source} event file", fileNote);
            }
            return new DiagnosticResult<XElement>([], source, fileError ?? "This session has no retained readable events.");
        }
        string note = fileEvents is null ? "Shows up to 200 retained ring-buffer events." :
            "Shows up to 200 events from the ring buffer and event file. " + fileNote;
        if (SqlServerEventXml.IsIncomplete(ring))
        {
            note += " The server reports dropped or truncated events.";
        }
        if (fileError is not null)
        {
            note = fileError + " " + note;
        }
        var events = ring.Elements("event").Where(item => eventName is null || (string?)item.Attribute("name") == eventName);
        if (fileEvents is not null)
        {
            events = events.Concat(fileEvents).DistinctBy(item => item.ToString(SaveOptions.DisableFormatting));
        }
        return new DiagnosticResult<XElement>(events.OrderByDescending(ReadEventTime).Take(200).ToArray(),
            fileEvents is null ? $"{source} ring buffer" : $"{source} ring buffer and event file", note);
    }

    private static XElement? TryReadEventXml(string? xml)
    {
        if (string.IsNullOrEmpty(xml))
        {
            return null;
        }
        try
        {
            return SqlServerEventXml.ReadRoot(xml);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static string? ReadLocalEventPath(string? path, bool systemHealthRollover)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 3900 || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) || path.Contains("://", StringComparison.Ordinal) ||
            path.IndexOfAny(['*', '?', '\0']) >= 0 || !path.EndsWith(".xel", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        int file = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\')) + 1;
        return systemHealthRollover && path.AsSpan(file).StartsWith("system_health_", StringComparison.OrdinalIgnoreCase)
            ? path[..file] + "system_health_*.xel" : path;
    }

    private static DeadlockReport? ReadDeadlock(XElement item, string source)
    {
        var value = SqlServerEventXml.ValueElement(item, "data", "xml_report");
        var graph = value?.Element("deadlock") ?? TryReadEventXml(value?.Value);
        if (graph?.Name != "deadlock")
        {
            return null;
        }
        var processes = graph.Element("process-list")?.Elements("process").ToArray() ?? [];
        var victimIds = graph.Element("victim-list")?.Elements("victimProcess").Select(process => (string?)process.Attribute("id"))
            .OfType<string>().ToHashSet(StringComparer.Ordinal) ?? [];
        var victims = processes.Where(process => victimIds.Contains((string?)process.Attribute("id") ?? ""))
            .Select(process => (string?)process.Attribute("spid")).OfType<string>().Distinct().ToArray();
        string summary = victims.Length == 0 ? $"{processes.Length} participants" :
            $"Victim session {string.Join(", ", victims)} · {processes.Length} participants";
        return new DeadlockReport(ReadEventTime(item), summary, LimitEventText(graph.ToString()), source);
    }

    private static DateTimeOffset? ReadEventTime(XElement item) =>
        DateTimeOffset.TryParse((string?)item.Attribute("timestamp"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp.ToUniversalTime() : null;

    private static long? ReadEventSession(XElement item) =>
        long.TryParse(SqlServerEventXml.Value(item, "action", "session_id"), CultureInfo.InvariantCulture, out long session)
            ? session : null;

    private static string LimitEventText(string text) => text.Length <= 128_000 ? text : text[..128_000] + "\n[Display shortened]";
}
