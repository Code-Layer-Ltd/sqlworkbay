using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.PostgreSql;
using SqlWorkbay.Sqlite;

namespace SqlWorkbay.App;

internal sealed class PostgreSqlDatabaseConnection : DatabaseConnection
{
    private readonly PostgreSqlConnectionOptions _options;
    private readonly PostgreSqlCatalog _catalog;

    internal PostgreSqlDatabaseConnection(ConnectionRequest request)
    {
        var preferences = request.Preferences;
        _options = new PostgreSqlConnectionOptions(preferences.Host, preferences.Port, preferences.User, request.Secret)
        {
            Database = preferences.Database,
            TlsMode = preferences.DisableTls ? PostgreSqlTlsMode.Disable :
                preferences.TlsMode == MySqlTlsMode.VerifyIdentity ? PostgreSqlTlsMode.VerifyFull : PostgreSqlTlsMode.Require,
            RootCertificate = preferences.CaCertificateFile
        };
        _catalog = new PostgreSqlCatalog(_options);
    }

    internal override Task<IDatabaseSession> ConnectAsync(string? database, CancellationToken token) =>
        PostgreSqlSession.ConnectAsync(_options, database, token);

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token) =>
        _catalog.ListDatabasesAsync(token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token) =>
        _catalog.ListObjectsAsync(database, token);

    internal override Task<IReadOnlyList<string>> ListSchemasAsync(string database, CancellationToken token) =>
        _catalog.ListSchemasAsync(database, token);

    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string database, string? schema, string table,
        CancellationToken token) => _catalog.ListColumnsAsync(database, schema, table, token);

    internal override Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject table, CatalogPart part,
        CancellationToken token) => part == CatalogPart.Indexes ? _catalog.ListIndexesAsync(table, token) :
        base.ListTableMembersAsync(table, part, token);

    internal override Task<bool> RequiresConfirmationAsync(string sql, string version, int firstLine) =>
        Task.Run(() => PostgreSqlEditorLanguage.RequiresConfirmation(sql));
}

internal sealed class SqliteDatabaseConnection(ConnectionRequest request) : DatabaseConnection
{
    private readonly SqliteCatalog _catalog = new(request.Preferences.FilePath!);

    internal override Task<IDatabaseSession> ConnectAsync(string? database, CancellationToken token) =>
        _catalog.ConnectAsync(database, token);

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token) =>
        _catalog.ListDatabasesAsync(token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token) =>
        _catalog.ListObjectsAsync(database, token);

    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string database, string? schema, string table,
        CancellationToken token) => _catalog.ListColumnsAsync(database, schema, table, token);

    internal override Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject table, CatalogPart part,
        CancellationToken token) => part == CatalogPart.Indexes ? _catalog.ListIndexesAsync(table, token) :
        base.ListTableMembersAsync(table, part, token);

    internal override Task<bool> RequiresConfirmationAsync(string sql, string version, int firstLine) =>
        Task.Run(() => SqliteStatements.RequiresConfirmation(sql));
}
