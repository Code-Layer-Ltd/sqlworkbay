using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.Sqlite;

internal sealed class SqliteDatabaseConnection(ConnectionRequest Request) : DatabaseConnection
{
    private readonly SqliteCatalog Catalog = new(Request.Preferences.FilePath!, Request.Preferences.ReadOnly);

    internal override Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token) =>
        Catalog.ConnectAsync(Database, Token);

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) =>
        Catalog.ListDatabasesAsync(Token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        Catalog.ListObjectsAsync(Database, Token);

    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token) => Catalog.ListColumnsAsync(Database, Schema, Table, Token);

    internal override Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject Table, CatalogPart Part,
        CancellationToken Token) => Part == CatalogPart.Indexes ? Catalog.ListIndexesAsync(Table, Token) :
        base.ListTableMembersAsync(Table, Part, Token);

    internal override Task<bool> RequiresConfirmationAsync(string Sql, string Version, int FirstLine) =>
        Task.Run(() => SqliteStatements.RequiresConfirmation(Sql));

    internal override bool SupportsQueryPreview => true;
    internal override string? BoundedPreviewSql(string Sql, int Limit, int FirstLine) => SqliteStatements.BoundedPreviewSql(Sql, Limit);
}
