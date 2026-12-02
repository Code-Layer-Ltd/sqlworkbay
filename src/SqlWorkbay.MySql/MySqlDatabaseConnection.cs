using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.MySql;

internal sealed partial class MySqlDatabaseConnection(ConnectionRequest Request) : DatabaseConnection
{
    internal MySqlConnectionOptions Options { get; } = new(Request.Preferences.Host, Request.Preferences.Port,
        Request.Preferences.User, Request.Secret)
    {
        Database = Request.Preferences.Database,
        TlsMode = Request.Preferences.TlsMode == ConnectionTlsMode.VerifyIdentity ? MySqlTlsMode.VerifyIdentity : MySqlTlsMode.RequireEncryption,
        CaCertificateFile = Request.Preferences.CaCertificateFile
    };

    internal MySqlCatalog Catalog => field ??= new(Options);

    internal override async Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token) =>
        await MySqlSession.ConnectAsync(Options, Database ?? Options.Database, Token).ConfigureAwait(false);

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token) => Catalog.ListSchemasAsync(Token);

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        Catalog.ListObjectsAsync(Database, Token);

    internal override async Task<IReadOnlyList<CatalogMemberPath>?> ListMemberPathsAsync(string Database, CancellationToken Token) =>
        await Catalog.ListMemberPathsAsync(Database, Token).ConfigureAwait(false);

    internal override async Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token)
    {
        var Columns = await Catalog.ListColumnsAsync(Database, Table, Token).ConfigureAwait(false);
        return Columns.Select(Column => new CatalogColumn(Column.Name, Column.Definition)).ToArray();
    }

    internal override async Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject Table, CatalogPart Part,
        CancellationToken Token)
    {
        var Members = await Catalog.ListTableMembersAsync(Table, (TablePartKind)Part, Token).ConfigureAwait(false);
        return Members.Select(Member => new CatalogMember(Member.Name, (CatalogMemberKind)Member.Kind, Member.Definition)).ToArray();
    }

    internal override Task<IReadOnlyList<CatalogColumn>> ListCompletionColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token) => Catalog.ListCompletionColumnsAsync(Database, Table, Token);

    internal override Task<bool> RequiresConfirmationAsync(string Sql, string Version, int FirstLine) =>
        Task.FromResult(MySqlUpdateGuard.RequiresConfirmation(Sql, Version));
}
