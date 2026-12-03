using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal abstract partial class DatabaseConnection
{
    internal abstract Task<IDatabaseSession> ConnectAsync(string? Database, CancellationToken Token);
    internal abstract Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken Token);
    internal abstract Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string Database, CancellationToken Token);
    internal abstract Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token);

    internal virtual Task<IReadOnlyList<CatalogColumn>> ListCompletionColumnsAsync(string Database, string? Schema, string Table,
        CancellationToken Token) => ListColumnsAsync(Database, Schema, Table, Token);

    internal virtual Task<IReadOnlyList<string>> ListSchemasAsync(string Database, CancellationToken Token) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    internal virtual Task<IReadOnlyList<CatalogMemberPath>?> ListMemberPathsAsync(string Database, CancellationToken Token) =>
        Task.FromResult<IReadOnlyList<CatalogMemberPath>?>(null);

    internal virtual string? QuoteIdentifier(string Identifier) => null;
    internal virtual string? QualifiedName(DatabaseObject Item) => null;

    internal virtual Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject Table, CatalogPart Part,
        CancellationToken Token) => Part == CatalogPart.Columns ? ListColumnMembersAsync(Table, Token) :
        throw new NotSupportedException($"This provider does not expose {Part.ToString().ToLowerInvariant()}.");

    internal async Task<IReadOnlyList<CatalogMember>> ListColumnMembersAsync(DatabaseObject Table, CancellationToken Token)
    {
        var Columns = await ListColumnsAsync(Table.DatabaseName, Table.Schema, Table.Name, Token).ConfigureAwait(false);
        return Columns.Select(Column => new CatalogMember(Column.Name, CatalogMemberKind.Column, Column.Definition)).ToArray();
    }

    internal virtual Task<bool> RequiresConfirmationAsync(string Sql, string Version, int FirstLine) =>
        Task.FromResult(false);

    internal virtual bool SupportsQueryPreview => false;
    internal virtual string? BoundedPreviewSql(string Sql, int Limit, int FirstLine) => null;

    internal virtual Task<QuerySummary> ExecuteAsync(IDatabaseSession Session, string Sql, Func<QueryUpdate, ValueTask> Publish,
        CancellationToken Token, int DefaultSelectLimit, int FirstLine, StructuredValueStore? ValueStore = null) =>
        Session.ExecuteAsync(Sql, Publish, Token, DefaultSelectLimit, ValueStore);
}
