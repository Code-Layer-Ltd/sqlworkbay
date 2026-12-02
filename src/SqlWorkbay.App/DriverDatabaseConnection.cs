using System.Data.Common;
using SqlWorkbay.Core;
using SqlWorkbay.Drivers;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.App;

internal sealed class DriverDatabaseConnection(Func<DbConnection> create) : DatabaseConnection
{
    private readonly DriverCatalog _catalog = new(create);
    private DriverIdentifierQuoting _quoting = DriverIdentifierQuoting.Ansi;
    private string? _database;

    internal override async Task<IDatabaseSession> ConnectAsync(string? database, CancellationToken token)
    {
        var session = await DriverSession.ConnectAsync(create, database, token).ConfigureAwait(false);
        if (_database is null)
        {
            _quoting = session.IdentifierQuoting;
            _database = session.CurrentDatabase;
        }
        return session;
    }

    internal override Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return _database is { } database ? Task.FromResult<IReadOnlyList<string>>([database]) : _catalog.ListDatabasesAsync(token);
    }

    internal override Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token) =>
        _catalog.ListObjectsAsync(database, token);

    internal override Task<IReadOnlyList<string>> ListSchemasAsync(string database, CancellationToken token) =>
        _catalog.ListSchemasAsync(database, token);

    internal override Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string database, string? schema, string table,
        CancellationToken token) => _catalog.ListColumnsAsync(database, schema, table, token);

    // Keep the existing confirmation for common UPDATE syntax. Unfamiliar UPDATE syntax also prompts.
    internal override Task<bool> RequiresUpdateConfirmationAsync(string sql, string version, int firstLine) =>
        Task.Run(() => SqlServerLanguage.RequiresConfirmation(sql, firstLine));

    internal override string QuoteIdentifier(string identifier) => _quoting.Quote(identifier);
    internal override string QualifiedName(DatabaseObject item) => _quoting.QualifiedName(item);
}
