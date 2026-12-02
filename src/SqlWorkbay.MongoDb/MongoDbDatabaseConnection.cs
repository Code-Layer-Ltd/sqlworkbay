using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.MongoDb;

internal sealed class MongoDbDatabaseConnection(ConnectionRequest Request) : DatabaseConnection, IDisposable
{
    private readonly MongoDbCatalog Catalog = new(Request.Secret);

    internal override Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token) =>
        Catalog.ConnectAsync(Database, Token);

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) => Catalog.ListDatabasesAsync(Token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        Catalog.ListObjectsAsync(Database, Token);

    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token) => Task.FromResult<IReadOnlyList<CatalogColumn>>([]);

    public void Dispose() => Catalog.Dispose();
}
