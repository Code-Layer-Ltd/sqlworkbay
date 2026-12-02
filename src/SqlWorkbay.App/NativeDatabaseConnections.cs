using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.PostgreSql;
using SqlWorkbay.Sqlite;

namespace SqlWorkbay.App;

internal sealed class PostgreSqlDatabaseConnection : DatabaseConnection
{
    private readonly PostgreSqlConnectionOptions Options;
    private readonly PostgreSqlCatalog Catalog;

    internal PostgreSqlDatabaseConnection(ConnectionRequest Request)
    {
        var Preferences = Request.Preferences;
        Options = new PostgreSqlConnectionOptions(Preferences.Host, Preferences.Port, Preferences.User, Request.Secret)
        {
            Database = Preferences.Database,
            TlsMode = Preferences.DisableTls ? PostgreSqlTlsMode.Disable :
                Preferences.TlsMode == MySqlTlsMode.VerifyIdentity ? PostgreSqlTlsMode.VerifyFull : PostgreSqlTlsMode.Require,
            RootCertificate = Preferences.CaCertificateFile
        };
        Catalog = new PostgreSqlCatalog(Options);
    }

    internal override Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token) =>
        PostgreSqlSession.ConnectAsync(Options, Database, Token);

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) =>
        Catalog.ListDatabasesAsync(Token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        Catalog.ListObjectsAsync(Database, Token);

    internal override Task<IReadOnlyList<string>> ListSchemasAsync(string Database, CancellationToken Token) =>
        Catalog.ListSchemasAsync(Database, Token);

    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token) => Catalog.ListColumnsAsync(Database, Schema, Table, Token);

    internal override Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject Table, CatalogPart Part,
        CancellationToken Token) => Part == CatalogPart.Indexes ? Catalog.ListIndexesAsync(Table, Token) :
        base.ListTableMembersAsync(Table, Part, Token);

    internal override Task<bool> RequiresConfirmationAsync(string Sql, string Version, int FirstLine) =>
        Task.Run(() => PostgreSqlEditorLanguage.RequiresConfirmation(Sql));
}

internal sealed class SqliteDatabaseConnection(ConnectionRequest Request) : DatabaseConnection
{
    private readonly SqliteCatalog Catalog = new(Request.Preferences.FilePath!);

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
}
