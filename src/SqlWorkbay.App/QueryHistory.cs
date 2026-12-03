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
    private static long LastChangeTicks;
    private readonly string LockPath;
    private readonly LocalJsonFile<HistorySnapshot> File;
    private readonly List<QueryHistoryEntry> HistoryEntries = [];
    private readonly List<HistoryChange> PendingChanges = [];
    private int Revision;

    internal QueryHistory(string Path)
    {
        LockPath = Path + ".lock";
        File = new LocalJsonFile<HistorySnapshot>(Path,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                IgnoreReadOnlyProperties = true,
                Converters = { new HistorySnapshotConverter() }
            }, SizeLimit: 2 * 1024 * 1024);
        try
        {
            HistoryEntries.AddRange(LoadEntries().Entries);
            Trim(HistoryEntries);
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
        var Entry = new QueryHistoryEntry(NextTimestamp(), Server, Database, Sql, Engine, ProfileId, ConnectionLabel);
        HistoryEntries.Insert(0, Entry);
        Trim(HistoryEntries);
        ScheduleSave(new(Entry.SubmittedAt, Entry));
        Changed?.Invoke();
    }

    internal void Clear()
    {
        HistoryEntries.Clear();
        ScheduleSave(new(NextTimestamp(), null));
        Changed?.Invoke();
    }

    internal async Task RefreshAsync()
    {
        int Expected = Revision;
        if (PendingChanges.Count != 0)
        {
            return;
        }
        try
        {
            var Snapshot = await Task.Run(LoadEntries);
            if (Expected == Revision)
            {
                Trim(Snapshot.Entries);
                HistoryEntries.Clear();
                HistoryEntries.AddRange(Snapshot.Entries);
                Error = null;
                Changed?.Invoke();
            }
        }
        catch (Exception Failure) when (Failure is IOException or UnauthorizedAccessException or JsonException)
        {
            if (Expected == Revision)
            {
                Error = $"Could not load query history. {Failure.Message}";
                Changed?.Invoke();
            }
        }
    }

    private static DateTimeOffset NextTimestamp()
    {
        while (true)
        {
            long Previous = Volatile.Read(ref LastChangeTicks);
            long Next = Math.Max(DateTimeOffset.UtcNow.UtcTicks, Previous + 1);
            if (Interlocked.CompareExchange(ref LastChangeTicks, Next, Previous) == Previous)
            {
                return new DateTimeOffset(Next, TimeSpan.Zero);
            }
        }
    }

    private HistorySnapshot LoadEntries()
    {
        var Snapshot = File.Load() ?? new HistorySnapshot([], default);
        return Snapshot with { Entries = (Snapshot.Entries ?? []).Where(Entry =>
            Entry is { Sql.Length: > 0 and <= MaxStatementCharacters, Server: not null } &&
            Entry.SubmittedAt > Snapshot.ClearedThrough).ToList() };
    }

    private static void Trim(List<QueryHistoryEntry> Entries)
    {
        int Total = 0;
        int Keep = 0;
        while (Keep < Entries.Count && Keep < MaxEntries)
        {
            Total += Entries[Keep].Sql.Length;
            if (Total > MaxCharacters)
            {
                break;
            }
            Keep++;
        }
        Entries.RemoveRange(Keep, Entries.Count - Keep);
    }

    private void ScheduleSave(HistoryChange Change)
    {
        Revision++;
        PendingChanges.Add(Change);
        if (PendingWrites.IsCompleted)
        {
            PendingWrites = SaveAsync();
        }
    }

    private async Task SaveAsync()
    {
        while (PendingChanges.Count > 0)
        {
            var Changes = PendingChanges.ToArray();
            try
            {
                var Saved = await Task.Run(() => MergeAndSaveAsync(Changes));
                PendingChanges.RemoveRange(0, Changes.Length);
                Saved = ApplyChanges(Saved, PendingChanges);
                HistoryEntries.Clear();
                HistoryEntries.AddRange(Saved.Entries);
                Error = null;
            }
            catch (Exception ExceptionValue) when (ExceptionValue is IOException or UnauthorizedAccessException or JsonException)
            {
                Error = $"Could not save query history. {ExceptionValue.Message}";
            }
            Changed?.Invoke();
            if (Error is not null)
            {
                return;
            }
        }
    }

    private async Task<HistorySnapshot> MergeAndSaveAsync(HistoryChange[] Changes)
    {
        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        using var Lease = await AcquireAsync(Timeout.Token).ConfigureAwait(false);
        HistorySnapshot Snapshot;
        try
        {
            Snapshot = LoadEntries();
        }
        catch (JsonException)
        {
            // Replace unreadable history with new submissions.
            Snapshot = new([], default);
        }
        Snapshot = ApplyChanges(Snapshot, Changes);
        await File.SaveAsync(Snapshot, CancellationToken.None).ConfigureAwait(false);
        return Snapshot;
    }

    private async Task<FileStream> AcquireAsync(CancellationToken Token)
    {
        while (true)
        {
            try
            {
                return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException Error) when (Error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
            {
                try
                {
                    await Task.Delay(35, Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw new IOException("Another window is writing query history.", Error);
                }
            }
        }
    }

    private static HistorySnapshot ApplyChanges(HistorySnapshot Snapshot, IEnumerable<HistoryChange> Changes)
    {
        var Cleared = Snapshot.ClearedThrough;
        foreach (var Change in Changes)
        {
            if (Change.Entry is null)
            {
                if (Change.At > Cleared)
                {
                    Cleared = Change.At;
                    Snapshot.Entries.RemoveAll(Entry => Entry.SubmittedAt <= Cleared);
                }
            }
            else if (Change.At > Cleared)
            {
                Snapshot.Entries.Insert(0, Change.Entry);
            }
        }
        Snapshot.Entries.Sort((First, Second) => Second.SubmittedAt.CompareTo(First.SubmittedAt));
        Trim(Snapshot.Entries);
        return Snapshot with { ClearedThrough = Cleared };
    }

    private sealed record HistoryChange(DateTimeOffset At, QueryHistoryEntry? Entry);
    private sealed record HistorySnapshot(List<QueryHistoryEntry> Entries, DateTimeOffset ClearedThrough);

    private sealed class HistorySnapshotConverter : JsonConverter<HistorySnapshot>
    {
        public override HistorySnapshot Read(ref Utf8JsonReader Reader, Type Type, JsonSerializerOptions Options)
        {
            if (Reader.TokenType == JsonTokenType.StartArray)
            {
                return new(JsonSerializer.Deserialize<List<QueryHistoryEntry>>(ref Reader, Options) ?? [], default);
            }
            using var Document = JsonDocument.ParseValue(ref Reader);
            var Root = Document.RootElement;
            if (Root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Invalid query history.");
            }
            var Entries = Root.TryGetProperty("entries", out var Items) ? Items.Deserialize<List<QueryHistoryEntry>>(Options) : null;
            return new(Entries ?? [], Root.TryGetProperty("clearedThrough", out var At) &&
                At.ValueKind == JsonValueKind.String && At.TryGetDateTimeOffset(out var Cleared)
                ? Cleared : default);
        }

        public override void Write(Utf8JsonWriter Writer, HistorySnapshot Value, JsonSerializerOptions Options) =>
            JsonSerializer.Serialize(Writer, new { Value.Entries, Value.ClearedThrough }, Options);
    }
}
