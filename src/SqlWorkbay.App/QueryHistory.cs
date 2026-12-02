using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed record QueryHistoryEntry(DateTimeOffset SubmittedAt, string Server, string? Database, string Sql,
    DatabaseEngine Engine = DatabaseEngine.MySql, Guid? ProfileId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ConnectionLabel = null)
{
    public DateTime LocalTime => SubmittedAt.LocalDateTime;
    public string EngineName => DatabaseProviders.NameFor(Engine);
    public string DisplayServer => ConnectionLabel ?? Server;
    public string Summary
    {
        get
        {
            var firstLine = Sql.AsSpan(0, Math.Min(Sql.Length, 256));
            int newline = firstLine.IndexOfAny('\r', '\n');
            return newline >= 0 ? firstLine[..newline].ToString() : firstLine.Length == Sql.Length ? Sql : string.Concat(firstLine, "…");
        }
    }
}

internal sealed class QueryHistory
{
    private const int MaxEntries = 100;
    private const int MaxCharacters = 256 * 1024;
    private const int MaxStatementCharacters = 64 * 1024;
    private readonly LocalJsonFile<QueryHistoryEntry[]> _file;
    private readonly List<QueryHistoryEntry> _entries = [];
    private QueryHistoryEntry[]? _pendingSnapshot;

    internal QueryHistory(string path)
    {
        _file = new LocalJsonFile<QueryHistoryEntry[]>(path,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                IgnoreReadOnlyProperties = true
            }, sizeLimit: 2 * 1024 * 1024);
        try
        {
            _entries.AddRange((_file.Load() ?? []).Where(entry =>
                entry is { Sql.Length: > 0 and <= MaxStatementCharacters, Server: not null }));
            Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Error = $"Could not load query history. {exception.Message}";
        }
    }

    internal string? Error { get; private set; }
    internal IReadOnlyList<QueryHistoryEntry> Entries => _entries;
    internal event Action? Changed;
    internal Task PendingWrites { get; private set; } = Task.CompletedTask;

    internal void Record(string server, string? database, string sql, DatabaseEngine engine = DatabaseEngine.MySql,
        Guid? profileId = null, string? connectionLabel = null)
    {
        if (sql.Length > MaxStatementCharacters)
        {
            return;
        }
        _entries.Insert(0, new QueryHistoryEntry(DateTimeOffset.UtcNow, server, database, sql, engine, profileId, connectionLabel));
        Trim();
        ScheduleSave();
        Changed?.Invoke();
    }

    internal void Clear()
    {
        _entries.Clear();
        ScheduleSave();
        Changed?.Invoke();
    }

    private void Trim()
    {
        int total = 0;
        int keep = 0;
        while (keep < _entries.Count && keep < MaxEntries)
        {
            total += _entries[keep].Sql.Length;
            if (total > MaxCharacters)
            {
                break;
            }
            keep++;
        }
        _entries.RemoveRange(keep, _entries.Count - keep);
    }

    private void ScheduleSave()
    {
        _pendingSnapshot = _entries.ToArray();
        if (PendingWrites.IsCompleted)
        {
            PendingWrites = SaveAsync();
        }
    }

    private async Task SaveAsync()
    {
        while (_pendingSnapshot is { } snapshot)
        {
            string? previousError = Error;
            _pendingSnapshot = null;
            try
            {
                await Task.Run(() => _file.SaveAsync(snapshot, CancellationToken.None));
                Error = null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Error = $"Could not save query history. {exception.Message}";
            }
            if (Error != previousError)
            {
                Changed?.Invoke();
            }
        }
    }
}
