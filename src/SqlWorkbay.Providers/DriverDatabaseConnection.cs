using System.Data.Common;
using SqlWorkbay.Core;
using SqlWorkbay.Drivers;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.Providers;

internal sealed class DriverDatabaseConnection(Func<DbConnection> Create) : DatabaseConnection
{
    private readonly DriverCatalog Catalog = new(Create);
    private DriverIdentifierQuoting Quoting = DriverIdentifierQuoting.Ansi;
    private string? Database;

    internal override async Task<IDatabaseSession> ConnectAsync(string? TargetDatabase, CancellationToken Token)
    {
        var Session = await DriverSession.ConnectAsync(Create, TargetDatabase, Token).ConfigureAwait(false);
        if (Database is null)
        {
            Quoting = Session.IdentifierQuoting;
            Database = Session.CurrentDatabase;
        }
        return Session;
    }

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        return Database is { } TargetDatabase ? Task.FromResult<IReadOnlyList<string>>([TargetDatabase]) : Catalog.ListDatabasesAsync(Token);
    }

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token) =>
        Catalog.ListObjectsAsync(Database, Token);

    internal override Task<IReadOnlyList<string>> ListSchemasAsync(string Database, CancellationToken Token) =>
        Catalog.ListSchemasAsync(Database, Token);

    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token) => Catalog.ListColumnsAsync(Database, Schema, Table, Token);

    internal override Task<bool> RequiresConfirmationAsync(string Sql, string Version, int FirstLine) =>
        Task.Run(() => SqlServerLanguage.RequiresConfirmation(Sql, FirstLine));

    internal override string QuoteIdentifier(string Identifier) => Quoting.Quote(Identifier);
    internal override string QualifiedName(DatabaseObject Item) => Quoting.QualifiedName(Item);
}
