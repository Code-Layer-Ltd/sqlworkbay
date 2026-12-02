using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.App;

internal sealed class MySqlDatabaseConnection(ConnectionRequest request) : DatabaseConnection
{
    internal MySqlConnectionOptions Options { get; } = new(request.Preferences.Host, request.Preferences.Port,
        request.Preferences.User, request.Secret)
    {
        Database = request.Preferences.Database,
        TlsMode = request.Preferences.TlsMode,
        CaCertificateFile = request.Preferences.CaCertificateFile
    };

    internal MySqlCatalog Catalog => field ??= new(Options);

    internal override async Task<IDatabaseSession> ConnectAsync(string? database, CancellationToken token) =>
        await MySqlSession.ConnectAsync(Options, database ?? Options.Database, token).ConfigureAwait(false);

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token) => Catalog.ListSchemasAsync(token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token) =>
        Catalog.ListObjectsAsync(database, token);

    internal override async Task<IReadOnlyList<CatalogMemberPath>?> ListMemberPathsAsync(string database, CancellationToken token) =>
        await Catalog.ListMemberPathsAsync(database, token).ConfigureAwait(false);

    internal override async Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string database, string? schema, string table,
        CancellationToken token)
    {
        var columns = await Catalog.ListColumnsAsync(database, table, token).ConfigureAwait(false);
        return columns.Select(column => new CatalogColumn(column.Name, column.Definition)).ToArray();
    }

    internal override async Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject table, CatalogPart part,
        CancellationToken token)
    {
        var members = await Catalog.ListTableMembersAsync(table, (TablePartKind)part, token).ConfigureAwait(false);
        return members.Select(member => new CatalogMember(member.Name, (CatalogMemberKind)member.Kind, member.Definition)).ToArray();
    }

    internal override Task<IReadOnlyList<CatalogColumn>> ListCompletionColumnsAsync(string database, string? schema, string table,
        CancellationToken token) => Catalog.ListCompletionColumnsAsync(database, table, token);

    internal override Task<bool> RequiresUpdateConfirmationAsync(string sql, string version, int firstLine) =>
        Task.FromResult(MySqlUpdateGuard.RequiresConfirmation(sql, version));
}

internal sealed class SqlServerDatabaseConnection(ConnectionRequest request) : DatabaseConnection
{
    internal SqlServerConnectionOptions Options { get; } = new(request.Preferences.Host,
        request.Preferences.Port == 0 ? null : request.Preferences.Port, request.Preferences.User, request.Secret)
    {
        Database = request.Preferences.Database,
        IntegratedSecurity = request.Preferences.IntegratedSecurity,
        TrustServerCertificate = request.Preferences.TlsMode == MySqlTlsMode.RequireEncryption,
        CertificateHostName = request.Preferences.CertificateHostName ?? ""
    };

    internal SqlServerCatalog Catalog => field ??= new(Options);

    internal override async Task<IDatabaseSession> ConnectAsync(string? database, CancellationToken token) =>
        await SqlServerSession.ConnectAsync(Options, database, token).ConfigureAwait(false);

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token) => Catalog.ListDatabasesAsync(token);

    internal override Task<IReadOnlyList<string>> ListSchemasAsync(string database, CancellationToken token) =>
        Catalog.ListSchemasAsync(database, token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token) =>
        Catalog.ListObjectsAsync(database, token);

    internal override async Task<IReadOnlyList<CatalogMemberPath>?> ListMemberPathsAsync(string database, CancellationToken token) =>
        await Catalog.ListMemberPathsAsync(database, token).ConfigureAwait(false);

    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string database, string? schema, string table,
        CancellationToken token) => Catalog.ListColumnsAsync(database, schema, table, token);

    internal override Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject table, CatalogPart part,
        CancellationToken token) => Catalog.ListTableMembersAsync(table, part, token);

    internal override Task<bool> RequiresUpdateConfirmationAsync(string sql, string version, int firstLine) =>
        Task.Run(() => SqlServerLanguage.RequiresConfirmation(sql, firstLine));

    internal override Task<QuerySummary> ExecuteAsync(IDatabaseSession session, string sql, Func<QueryUpdate, ValueTask> publish,
        CancellationToken token, int defaultSelectLimit, int firstLine) =>
        ((SqlServerSession)session).ExecuteScriptAsync(sql, publish, token, defaultSelectLimit, firstLine);
}
