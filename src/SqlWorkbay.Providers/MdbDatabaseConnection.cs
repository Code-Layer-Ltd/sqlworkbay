using SqlWorkbay.Core;
using SqlWorkbay.Mdb;

namespace SqlWorkbay.Providers;

internal sealed class MdbDatabaseConnection(ConnectionRequest Request) : DatabaseConnection
{
    private readonly MdbCatalog Catalog = new(Request.Preferences.FilePath!);

    internal override async Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token) =>
        await Catalog.ConnectAsync(Database, Token).ConfigureAwait(false);

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) => Catalog.ListDatabasesAsync(Token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        Catalog.ListObjectsAsync(Database, Token);

    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token) => Catalog.ListColumnsAsync(Database, Table, Token);
}
