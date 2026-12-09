using System.IO;
using System.Text.Json;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed record QueryDraft(Guid Id, int Number, string Sql, SqlFileReference? File = null, bool IsDirty = false,
    string? Title = null, bool IsPinned = false, DatabaseEngine Engine = DatabaseProviders.DefaultEngine,
    Guid? ProfileId = null, string? Target = null, string? Database = null, bool RequireConnectionSelection = false,
    string? ConnectionIdentity = null);

internal sealed record QueryWorkspace(Guid? ActiveDocument, QueryDraft[] Documents, Guid[]? Superseded = null,
    ConnectionPreferences[]? ConnectedServers = null);

internal sealed class QueryDraftStore(string DirectoryPath) : IDisposable
{
    internal const string SnapshotPattern = "workspace-*.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly List<Lease> Retired = [];
    private Lease? Workspace;

    internal string? ReadError { get; private set; }

    internal QueryWorkspace? Load()
    {
        Directory.CreateDirectory(DirectoryPath);
        using var Recovery = TryLock(Path.Combine(DirectoryPath, "recovery.lock"));
        if (Recovery is null)
        {
            return null;
        }

        var Recovered = new List<(Lease Lease, QueryWorkspace Snapshot)>();
        foreach (string FilePath in Directory.EnumerateFiles(DirectoryPath, SnapshotPattern)
            .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(FilePath).AsSpan("workspace-".Length), "N", out var Id))
            {
                continue;
            }

            FileStream? FileLock = null;
            try
            {
                FileLock = TryLock(FilePath + ".lock");
                if (FileLock is not null && SnapshotFile(FilePath).Load() is { } Snapshot)
                {
                    if (Snapshot.Documents?.Any(Document =>
                        Document is not { Number: > 0, Sql: not null } || Document.Id == Guid.Empty || !Enum.IsDefined(Document.Engine) ||
                        (Document.File is { } FileValue && !IsValidFile(FileValue))) != false)
                    {
                        throw new JsonException("Invalid query draft.");
                    }
                    Recovered.Add((new Lease(Id, FilePath, FileLock), Snapshot));
                    FileLock = null;
                }
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
            {
                ReadError ??= $"Could not restore {Path.GetFileName(FilePath)}. {Error.Message}";
            }
            finally
            {
                FileLock?.Dispose();
            }
        }

        var Superseded = Recovered.SelectMany(Item => Item.Snapshot.Superseded ?? []).ToHashSet();
        var Current = Recovered.Where(Item => !Superseded.Contains(Item.Lease.Id)).ToArray();
        if (Current.Length == 0)
        {
            foreach (var Item in Recovered)
            {
                Item.Lease.Lock.Dispose();
            }
            return null;
        }

        Workspace = Current[0].Lease;
        Retired.AddRange(Recovered.Select(Item => Item.Lease).Where(LeaseArgument => LeaseArgument != Workspace));
        return OmitEmptyQueries(Current[0].Snapshot with
        {
            Documents = Current.SelectMany(Item => Item.Snapshot.Documents).DistinctBy(Document => Document.Id).ToArray()
        });
    }

    internal async Task SaveAsync(QueryWorkspace Snapshot)
    {
        if (Workspace is null)
        {
            Directory.CreateDirectory(DirectoryPath);
            var Id = Guid.NewGuid();
            string FilePath = Path.Combine(DirectoryPath, $"workspace-{Id:N}.json");
            Workspace = new Lease(Id, FilePath, TryLock(FilePath + ".lock") ?? throw new IOException("The draft file is locked."));
        }

        // Record replacements in the new snapshot before removing any older copies.
        Snapshot = OmitEmptyQueries(Snapshot);
        await SnapshotFile(Workspace.Path).SaveAsync(Snapshot with { Superseded = Retired.Select(LeaseArgument => LeaseArgument.Id).ToArray() },
            CancellationToken.None).ConfigureAwait(false);
        for (int I = Retired.Count - 1; I >= 0; I--)
        {
            var LeaseValue = Retired[I];
            try
            {
                File.Delete(LeaseValue.Path);
                await LeaseValue.Lock.DisposeAsync().ConfigureAwait(false);
                Retired.RemoveAt(I);
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException)
            {
                // Recovery can skip this snapshot using the replacement recorded above.
            }
        }
    }

    public void Dispose()
    {
        Workspace?.Lock.Dispose();
        foreach (var Lease in Retired)
        {
            Lease.Lock.Dispose();
        }
    }

    private static LocalJsonFile<QueryWorkspace> SnapshotFile(string Path) => new(Path, JsonOptions, SizeLimit: int.MaxValue);

    private static QueryWorkspace OmitEmptyQueries(QueryWorkspace Snapshot)
    {
        var Documents = Snapshot.Documents.Where(Document => Document.File is not null || !string.IsNullOrWhiteSpace(Document.Sql)).ToArray();
        return Snapshot with
        {
            Documents = Documents,
            ActiveDocument = Documents.Any(Document => Document.Id == Snapshot.ActiveDocument) ? Snapshot.ActiveDocument : null
        };
    }

    private static bool IsValidFile(SqlFileReference File) =>
        File.Path is not null && Path.IsPathFullyQualified(File.Path) && Enum.IsDefined(File.Encoding) &&
        File.Hash is { Length: 64 };

    private static FileStream? TryLock(string Path)
    {
        try
        {
            return new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1,
                FileOptions.DeleteOnClose);
        }
        catch (IOException Exception) when (Exception.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
        {
            return null;
        }
    }

    private sealed record Lease(Guid Id, string Path, FileStream Lock);
}
