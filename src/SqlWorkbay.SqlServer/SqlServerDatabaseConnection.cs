using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.SqlServer;

internal sealed partial class SqlServerDatabaseConnection(ConnectionRequest Request) : DatabaseConnection
{
    internal SqlServerConnectionOptions Options { get; } = new(Request.Preferences.Host,
        Request.Preferences.Port == 0 ? null : Request.Preferences.Port, Request.Preferences.User, Request.Secret)
    {
        Database = Request.Preferences.Database,
        IntegratedSecurity = Request.Preferences.IntegratedSecurity,
        TrustServerCertificate = Request.Preferences.TlsMode == ConnectionTlsMode.RequireEncryption,
        CertificateHostName = Request.Preferences.CertificateHostName ?? ""
    };

    internal SqlServerCatalog Catalog => field ??= new(Options);

    internal override async Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token) =>
        await SqlServerSession.ConnectAsync(Options, Database, Token).ConfigureAwait(false);

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) => Catalog.ListDatabasesAsync(Token);

    internal override Task<IReadOnlyList<string>> ListSchemasAsync(string Database, CancellationToken Token) =>
        Catalog.ListSchemasAsync(Database, Token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        Catalog.ListObjectsAsync(Database, Token);

    internal override async Task<IReadOnlyList<CatalogMemberPath>?> ListMemberPathsAsync(string Database, CancellationToken Token) =>
        await Catalog.ListMemberPathsAsync(Database, Token).ConfigureAwait(false);

    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token) => Catalog.ListColumnsAsync(Database, Schema, Table, Token);

    internal override Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject Table, CatalogPart Part,
        CancellationToken Token) => Catalog.ListTableMembersAsync(Table, Part, Token);

    internal override Task<bool> RequiresConfirmationAsync(string Sql, string Version, int FirstLine) =>
        Task.Run(() => SqlServerLanguage.RequiresConfirmation(Sql, FirstLine));

    internal override bool SupportsQueryPreview => true;
    internal override string? BoundedPreviewSql(string Sql, int Limit, int FirstLine) =>
        SqlServerLanguage.BoundedPreviewSql(Sql, Limit, FirstLine);

    internal override Task<QuerySummary> ExecuteAsync(IDatabaseSession Session, string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int DefaultSelectLimit, int FirstLine, StructuredValueStore? ValueStore = null) =>
        ((SqlServerSession)Session).ExecuteScriptAsync(Sql, Publish, Token, DefaultSelectLimit, FirstLine, ValueStore);
}
