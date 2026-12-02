using SqlWorkbay.Core;

namespace SqlWorkbay.Mdb;

public sealed class MdbCatalog
{
    private readonly string _filePath;

    public MdbCatalog(string filePath)
    {
        _filePath = Path.GetFullPath(filePath);
        DatabaseName = Path.GetFileName(_filePath);
    }

    public string DatabaseName { get; }

    public Task<MdbSession> ConnectAsync(string? database, CancellationToken token) => Task.Run(() =>
    {
        if (!string.IsNullOrEmpty(database))
        {
            ValidateDatabase(DatabaseName, database);
        }

        var file = OpenFile();
        try
        {
            return new MdbSession(file, new Jet3MdbReader(file, token), DatabaseName);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }, token);

    public Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>>([DatabaseName]);
    }

    public Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token)
    {
        ValidateDatabase(DatabaseName, database);
        return ReadAsync<IReadOnlyList<DatabaseObject>>(reader => reader.TableNames
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(name => new DatabaseObject(DatabaseName, name, DatabaseObjectKind.Table)).ToArray(), token);
    }

    public Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(DatabaseObject table, CancellationToken token) =>
        ListColumnsAsync(table.DatabaseName, table.Name, token);

    public Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string database, string table, CancellationToken token)
    {
        ValidateDatabase(DatabaseName, database);
        return ReadAsync<IReadOnlyList<CatalogColumn>>(reader => reader.ReadColumns(table)
            .Select(column => new CatalogColumn(column.Name, column.TypeName)).ToArray(), token);
    }

    internal static void ValidateDatabase(string expected, string database)
    {
        if (!string.Equals(expected, database, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("This connection can only open its selected Access file.");
        }
    }

    private Task<T> ReadAsync<T>(Func<Jet3MdbReader, T> read, CancellationToken token) => Task.Run(() =>
    {
        using var file = OpenFile();
        return read(new Jet3MdbReader(file, token));
    }, token);

    private FileStream OpenFile() => new(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
}
