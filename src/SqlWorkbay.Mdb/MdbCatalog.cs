using SqlWorkbay.Core;

namespace SqlWorkbay.Mdb;

public sealed class MdbCatalog
{
    private readonly string FilePath;

    public MdbCatalog(string FilePathArgument)
    {
        FilePath = Path.GetFullPath(FilePathArgument);
        DatabaseName = Path.GetFileName(FilePath);
    }

    public string DatabaseName { get; }

    public Task<MdbSession> ConnectAsync(string? Database, CancellationToken Token) => Task.Run(() =>
    {
        if (!string.IsNullOrEmpty(Database))
        {
            ValidateDatabase(DatabaseName, Database);
        }

        var File = OpenFile();
        try
        {
            return new MdbSession(File, new Jet3MdbReader(File, Token), DatabaseName);
        }
        catch
        {
            File.Dispose();
            throw;
        }
    }, Token);

    public Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>>([DatabaseName]);
    }

    public Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token)
    {
        ValidateDatabase(DatabaseName, Database);
        return ReadAsync<IReadOnlyList<DatabaseObject>>(Reader => Reader.TableNames
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(Name => new DatabaseObject(DatabaseName, Name, DatabaseObjectKind.Table)).ToArray(), Token);
    }

    public Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(DatabaseObject Table, CancellationToken Token) =>
        ListColumnsAsync(Table.DatabaseName, Table.Name, Token);

    public Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string Table, CancellationToken Token)
    {
        ValidateDatabase(DatabaseName, Database);
        return ReadAsync<IReadOnlyList<CatalogColumn>>(Reader => Reader.ReadColumns(Table)
            .Select(Column => new CatalogColumn(Column.Name, Column.TypeName)).ToArray(), Token);
    }

    internal static void ValidateDatabase(string Expected, string Database)
    {
        if (!string.Equals(Expected, Database, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("This connection can only open its selected Access file.");
        }
    }

    private Task<T> ReadAsync<T>(Func<Jet3MdbReader, T> Read, CancellationToken Token) => Task.Run(() =>
    {
        using var File = OpenFile();
        return Read(new Jet3MdbReader(File, Token));
    }, Token);

    private FileStream OpenFile() => new(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
}
