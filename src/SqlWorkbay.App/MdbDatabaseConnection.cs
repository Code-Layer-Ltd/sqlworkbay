using SqlWorkbay.Core;
using SqlWorkbay.Mdb;

namespace SqlWorkbay.App;

internal sealed class MdbDatabaseConnection(ConnectionRequest request) : DatabaseConnection
{
    private readonly MdbCatalog _catalog = new(request.Preferences.FilePath!);

    internal override async Task<IDatabaseSession> ConnectAsync(string? database, CancellationToken token) =>
        await _catalog.ConnectAsync(database, token).ConfigureAwait(false);

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token) => _catalog.ListDatabasesAsync(token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token) =>
        _catalog.ListObjectsAsync(database, token);

    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string database, string? schema, string table,
        CancellationToken token) => _catalog.ListColumnsAsync(database, table, token);
}
