using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed record QueryHistoryEntry(DateTimeOffset SubmittedAt, string Server, string? Database, string Sql,
    DatabaseEngine Engine = DatabaseProviders.DefaultEngine, Guid? ProfileId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ConnectionLabel = null)
{
    public DateTime LocalTime => SubmittedAt.LocalDateTime;
    public string EngineName => DatabaseProviders.NameFor(Engine);
    public string DisplayServer => ConnectionLabel ?? Server;
    public string Summary
    {
        get
        {
            var FirstLine = Sql.AsSpan(0, Math.Min(Sql.Length, 256));
            int Newline = FirstLine.IndexOfAny('\r', '\n');
            return Newline >= 0 ? FirstLine[..Newline].ToString() : FirstLine.Length == Sql.Length ? Sql : string.Concat(FirstLine, "…");
        }
    }
}

internal sealed class QueryHistory
{
    private const int MaxEntries = 100;
    private const int MaxCharacters = 256 * 1024;
    private const int MaxStatementCharacters = 64 * 1024;
    private readonly LocalJsonFile<QueryHistoryEntry[]> File;
    private readonly List<QueryHistoryEntry> HistoryEntries = [];
    private QueryHistoryEntry[]? PendingSnapshot;

    internal QueryHistory(string Path)
    {
        File = new LocalJsonFile<QueryHistoryEntry[]>(Path,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                IgnoreReadOnlyProperties = true
            }, SizeLimit: 2 * 1024 * 1024);
        try
        {
            HistoryEntries.AddRange((File.Load() ?? []).Where(Entry =>
                Entry is { Sql.Length: > 0 and <= MaxStatementCharacters, Server: not null }));
            Trim();
        }
        catch (Exception ExceptionValue) when (ExceptionValue is IOException or UnauthorizedAccessException or JsonException)
        {
            Error = $"Could not load query history. {ExceptionValue.Message}";
        }
    }

    internal string? Error { get; private set; }
    internal IReadOnlyList<QueryHistoryEntry> Entries => HistoryEntries;
    internal event Action? Changed;
    internal Task PendingWrites { get; private set; } = Task.CompletedTask;

    internal void Record(string Server, string? Database, string Sql, DatabaseEngine Engine = DatabaseProviders.DefaultEngine,
        Guid? ProfileId = null, string? ConnectionLabel = null)
    {
        if (Sql.Length > MaxStatementCharacters)
        {
            return;
        }
        HistoryEntries.Insert(0, new QueryHistoryEntry(DateTimeOffset.UtcNow, Server, Database, Sql, Engine, ProfileId, ConnectionLabel));
        Trim();
        ScheduleSave();
        Changed?.Invoke();
    }

    internal void Clear()
    {
        HistoryEntries.Clear();
        ScheduleSave();
        Changed?.Invoke();
    }

    private void Trim()
    {
        int Total = 0;
        int Keep = 0;
        while (Keep < HistoryEntries.Count && Keep < MaxEntries)
        {
            Total += HistoryEntries[Keep].Sql.Length;
            if (Total > MaxCharacters)
            {
                break;
            }
            Keep++;
        }
        HistoryEntries.RemoveRange(Keep, HistoryEntries.Count - Keep);
    }

    private void ScheduleSave()
    {
        PendingSnapshot = HistoryEntries.ToArray();
        if (PendingWrites.IsCompleted)
        {
            PendingWrites = SaveAsync();
        }
    }

    private async Task SaveAsync()
    {
        while (PendingSnapshot is { } Snapshot)
        {
            string? PreviousError = Error;
            PendingSnapshot = null;
            try
            {
                await Task.Run(() => File.SaveAsync(Snapshot, CancellationToken.None));
                Error = null;
            }
            catch (Exception ExceptionValue) when (ExceptionValue is IOException or UnauthorizedAccessException)
            {
                Error = $"Could not save query history. {ExceptionValue.Message}";
            }
            if (Error != PreviousError)
            {
                Changed?.Invoke();
            }
        }
    }
}
