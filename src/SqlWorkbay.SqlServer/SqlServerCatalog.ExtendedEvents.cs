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

    public Task<DiagnosticResult<DiagnosticEventSession>> ListEventSessionsAsync(CancellationToken Token) =>
        ReadDiagnosticsAsync("master", """
            SELECT s.name, COALESCE(t.targets, N'')
            FROM sys.dm_xe_sessions AS s
            OUTER APPLY (
                SELECT STRING_AGG(CONVERT(nvarchar(max), target_name), N', ') AS targets
                FROM sys.dm_xe_session_targets WHERE event_session_address = s.address
            ) AS t
            ORDER BY s.name;
            """, null, Row => new DiagnosticEventSession(Row.GetString(0), Row.GetString(1)), "Active Extended Events sessions",
            "Choose a session to read its retained ring buffer or local event file.", Token);

    public async Task<DiagnosticResult<DiagnosticEvent>> ReadSessionEventsAsync(string Session, CancellationToken Token)
    {
        var Events = await ReadEventPayloadsAsync(Session, EventName: null, Token).ConfigureAwait(false);
        var Rows = Events.Rows.Where(Item => SqlServerEventXml.Value(Item, "action", "client_app_name") != DiagnosticsApplication &&
                SqlServerEventXml.Value(Item, "data", "statement")?.StartsWith(DiagnosticsMarker, StringComparison.Ordinal) != true)
            .Select(Item => new DiagnosticEvent(ReadEventTime(Item), (string?)Item.Attribute("name") ?? "(unnamed event)",
                ReadEventSession(Item), SqlServerEventXml.Value(Item, "action", "database_name") ??
                    SqlServerEventXml.Value(Item, "data", "database_name"),
                SqlServerEventXml.Value(Item, "data", "message") ?? SqlServerEventXml.Value(Item, "data", "statement") ??
                    SqlServerEventXml.Value(Item, "data", "batch_text") ?? SqlServerEventXml.Value(Item, "action", "sql_text"),
                LimitEventText(Item.ToString())))
            .ToArray();
        return new DiagnosticResult<DiagnosticEvent>(Rows, Events.Source, Events.Note);
    }

    public async Task<DiagnosticResult<DeadlockReport>> ReadDeadlocksAsync(CancellationToken Token, string Session = SystemHealthSession)
    {
        var Events = await ReadEventPayloadsAsync(Session, DeadlockEventName, Token).ConfigureAwait(false);
        var Reports = Events.Rows.Select(Item => ReadDeadlock(Item, Events.Source)).OfType<DeadlockReport>()
            .DistinctBy(Report => (Report.Timestamp, Report.Detail)).ToArray();
        return new DiagnosticResult<DeadlockReport>(Reports, Events.Source, Events.Note);
    }

    private async Task<DiagnosticResult<XElement>> ReadEventPayloadsAsync(string Session, string? EventName, CancellationToken Token)
    {
        string Source = $"Extended Events · {Session}";
        var Targets = await ReadDiagnosticsAsync("master", """
            SELECT t.target_name, t.target_data
            FROM sys.dm_xe_sessions AS s JOIN sys.dm_xe_session_targets AS t ON s.address = t.event_session_address
            WHERE s.name = @session AND t.target_name IN ('ring_buffer', 'event_file');
            """, Command => Command.Parameters.Add("@session", SqlDbType.NVarChar, 128).Value = Session,
            Row => (Name: Row.GetString(0), Xml: OptionalString(Row, 1)), Source, null, Token).ConfigureAwait(false);
        if (Targets.Rows.Count == 0)
        {
            return new DiagnosticResult<XElement>([], Source,
                Targets.Note ?? "This session is inactive or has no readable ring-buffer or event-file target.");
        }

        var (_, RingXml) = Targets.Rows.FirstOrDefault(Target => Target.Name == "ring_buffer");
        var (_, FileXml) = Targets.Rows.FirstOrDefault(Target => Target.Name == "event_file");
        var Ring = TryReadEventXml(RingXml);
        IReadOnlyList<XElement>? FileEvents = null;
        const string FileNote = "Event files show the latest retained records. Payloads over 512 KiB are omitted.";
        string? FileError = null;
        if (EventName == DeadlockEventName || Ring is null)
        {
            var FileRoot = TryReadEventXml(FileXml);
            string? Path = ReadLocalEventPath((string?)FileRoot?.Descendants("File").FirstOrDefault()?.Attribute("name"),
                SystemHealthRollover: Session == SystemHealthSession && EventName == DeadlockEventName);
            if (Path is not null)
            {
                try
                {
                    // SQL Server 2022 returned no rows with a parameterized event filter combined with a time filter.
                    string Filter = EventName == DeadlockEventName ? "WHERE object_name = N'xml_deadlock_report'" : "";
                    var File = await ReadDiagnosticsAsync("master", $"""
                        SELECT TOP (200) CASE WHEN DATALENGTH(event_data) <= 524288 THEN CONVERT(nvarchar(max), event_data) END
                        FROM sys.fn_xe_file_target_read_file(@path, NULL, NULL, NULL)
                        {Filter}
                        ORDER BY timestamp_utc DESC, file_name DESC, file_offset DESC;
                        """, Command => Command.Parameters.Add("@path", SqlDbType.NVarChar, 4000).Value = Path,
                        Row => TryReadEventXml(OptionalString(Row, 0)), $"{Source} event file", null, Token).ConfigureAwait(false);
                    if (File.Note is null)
                    {
                        FileEvents = File.Rows.OfType<XElement>().ToArray();
                    }
                    FileError = File.Note;
                }
                catch (SqlException) when (!Token.IsCancellationRequested)
                {
                    FileError = "SQL Server could not read the event file.";
                }
            }
            else if (FileXml is not null)
            {
                FileError = "The event file target has no readable local path.";
            }
        }

        if (Ring is null)
        {
            if (FileEvents is not null)
            {
                return new DiagnosticResult<XElement>(FileEvents, $"{Source} event file", FileNote);
            }
            return new DiagnosticResult<XElement>([], Source, FileError ?? "This session has no retained readable events.");
        }
        string Note = FileEvents is null ? "Shows up to 200 retained ring-buffer events." :
            "Shows up to 200 events from the ring buffer and event file. " + FileNote;
        if (SqlServerEventXml.IsIncomplete(Ring))
        {
            Note += " The server reports dropped or truncated events.";
        }
        if (FileError is not null)
        {
            Note = FileError + " " + Note;
        }
        var Events = Ring.Elements("event").Where(Item => EventName is null || (string?)Item.Attribute("name") == EventName);
        if (FileEvents is not null)
        {
            Events = Events.Concat(FileEvents).DistinctBy(Item => Item.ToString(SaveOptions.DisableFormatting));
        }
        return new DiagnosticResult<XElement>(Events.OrderByDescending(ReadEventTime).Take(200).ToArray(),
            FileEvents is null ? $"{Source} ring buffer" : $"{Source} ring buffer and event file", Note);
    }

    private static XElement? TryReadEventXml(string? Xml)
    {
        if (string.IsNullOrEmpty(Xml))
        {
            return null;
        }
        try
        {
            return SqlServerEventXml.ReadRoot(Xml);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static string? ReadLocalEventPath(string? Path, bool SystemHealthRollover)
    {
        if (string.IsNullOrWhiteSpace(Path) || Path.Length > 3900 || Path.StartsWith(@"\\", StringComparison.Ordinal) ||
            Path.StartsWith("//", StringComparison.Ordinal) || Path.Contains("://", StringComparison.Ordinal) ||
            Path.IndexOfAny(['*', '?', '\0']) >= 0 || !Path.EndsWith(".xel", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        int File = Math.Max(Path.LastIndexOf('/'), Path.LastIndexOf('\\')) + 1;
        return SystemHealthRollover && Path.AsSpan(File).StartsWith("system_health_", StringComparison.OrdinalIgnoreCase)
            ? Path[..File] + "system_health_*.xel" : Path;
    }

    private static DeadlockReport? ReadDeadlock(XElement Item, string Source)
    {
        var Value = SqlServerEventXml.ValueElement(Item, "data", "xml_report");
        var Graph = Value?.Element("deadlock") ?? TryReadEventXml(Value?.Value);
        if (Graph?.Name != "deadlock")
        {
            return null;
        }
        var Processes = Graph.Element("process-list")?.Elements("process").ToArray() ?? [];
        var VictimIds = Graph.Element("victim-list")?.Elements("victimProcess").Select(Process => (string?)Process.Attribute("id"))
            .OfType<string>().ToHashSet(StringComparer.Ordinal) ?? [];
        var Victims = Processes.Where(Process => VictimIds.Contains((string?)Process.Attribute("id") ?? ""))
            .Select(Process => (string?)Process.Attribute("spid")).OfType<string>().Distinct().ToArray();
        string Summary = Victims.Length == 0 ? $"{Processes.Length} participants" :
            $"Victim session {string.Join(", ", Victims)} · {Processes.Length} participants";
        return new DeadlockReport(ReadEventTime(Item), Summary, LimitEventText(Graph.ToString()), Source);
    }

    private static DateTimeOffset? ReadEventTime(XElement Item) =>
        DateTimeOffset.TryParse((string?)Item.Attribute("timestamp"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var Timestamp) ? Timestamp.ToUniversalTime() : null;

    private static long? ReadEventSession(XElement Item) =>
        long.TryParse(SqlServerEventXml.Value(Item, "action", "session_id"), CultureInfo.InvariantCulture, out long Session)
            ? Session : null;

    private static string LimitEventText(string Text) => Text.Length <= 128_000 ? Text : Text[..128_000] + "\n[Display shortened]";
}
