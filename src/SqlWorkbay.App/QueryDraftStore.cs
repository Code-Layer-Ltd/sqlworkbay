using System.IO;
using System.Text.Json;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed record QueryDraft(Guid Id, int Number, string Sql, SqlFileReference? File = null, bool IsDirty = false,
    string? Title = null, bool IsPinned = false, DatabaseEngine Engine = DatabaseEngine.MySql,
    Guid? ProfileId = null, string? Target = null, string? Database = null);

internal sealed record QueryWorkspace(Guid? ActiveDocument, QueryDraft[] Documents, Guid[]? Superseded = null,
    ConnectionPreferences[]? ConnectedServers = null);

internal sealed class QueryDraftStore(string directory) : IDisposable
{
    internal const string SnapshotPattern = "workspace-*.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly List<Lease> _retired = [];
    private Lease? _workspace;

    internal string? ReadError { get; private set; }

    internal QueryWorkspace? Load()
    {
        Directory.CreateDirectory(directory);
        using var recovery = TryLock(Path.Combine(directory, "recovery.lock"));
        if (recovery is null)
        {
            return null;
        }

        var recovered = new List<(Lease Lease, QueryWorkspace Snapshot)>();
        foreach (string path in Directory.EnumerateFiles(directory, SnapshotPattern)
            .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path).AsSpan("workspace-".Length), "N", out var id))
            {
                continue;
            }

            FileStream? fileLock = null;
            try
            {
                fileLock = TryLock(path + ".lock");
                if (fileLock is not null && SnapshotFile(path).Load() is { } snapshot)
                {
                    if (snapshot.Documents is null || snapshot.Documents.Any(document =>
                        document is not { Number: > 0, Sql: not null } || document.Id == Guid.Empty || !Enum.IsDefined(document.Engine) ||
                        (document.File is { } file && !IsValidFile(file))))
                    {
                        throw new JsonException("Invalid query draft.");
                    }
                    recovered.Add((new Lease(id, path, fileLock), snapshot));
                    fileLock = null;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                ReadError ??= $"Could not restore {Path.GetFileName(path)}. {exception.Message}";
            }
            finally
            {
                fileLock?.Dispose();
            }
        }

        var superseded = recovered.SelectMany(item => item.Snapshot.Superseded ?? []).ToHashSet();
        var current = recovered.Where(item => !superseded.Contains(item.Lease.Id)).ToArray();
        if (current.Length == 0)
        {
            foreach (var item in recovered)
            {
                item.Lease.Lock.Dispose();
            }
            return null;
        }

        _workspace = current[0].Lease;
        _retired.AddRange(recovered.Select(item => item.Lease).Where(lease => lease != _workspace));
        return current[0].Snapshot with
        {
            Documents = current.SelectMany(item => item.Snapshot.Documents).DistinctBy(document => document.Id).ToArray()
        };
    }

    internal async Task SaveAsync(QueryWorkspace snapshot)
    {
        if (_workspace is null)
        {
            Directory.CreateDirectory(directory);
            var id = Guid.NewGuid();
            string path = Path.Combine(directory, $"workspace-{id:N}.json");
            _workspace = new Lease(id, path, TryLock(path + ".lock") ?? throw new IOException("The draft file is locked."));
        }

        // Record replacements in the new snapshot before removing any older copies.
        await SnapshotFile(_workspace.Path).SaveAsync(snapshot with { Superseded = _retired.Select(lease => lease.Id).ToArray() },
            CancellationToken.None).ConfigureAwait(false);
        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            var lease = _retired[i];
            try
            {
                File.Delete(lease.Path);
                lease.Lock.Dispose();
                _retired.RemoveAt(i);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Recovery can skip this snapshot using the replacement recorded above.
            }
        }
    }

    public void Dispose()
    {
        _workspace?.Lock.Dispose();
        foreach (var lease in _retired)
        {
            lease.Lock.Dispose();
        }
    }

    private static LocalJsonFile<QueryWorkspace> SnapshotFile(string path) => new(path, JsonOptions, sizeLimit: int.MaxValue);

    private static bool IsValidFile(SqlFileReference file) =>
        file.Path is not null && Path.IsPathFullyQualified(file.Path) && Enum.IsDefined(file.Encoding) &&
        file.Hash is { Length: 64 };

    private static FileStream? TryLock(string path)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1,
                FileOptions.DeleteOnClose);
        }
        catch (IOException exception) when (exception.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
        {
            return null;
        }
    }

    private sealed record Lease(Guid Id, string Path, FileStream Lock);
}
