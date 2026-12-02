using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal abstract class DatabaseConnection
{
    internal abstract Task<IDatabaseSession> ConnectAsync(string? database, CancellationToken token);
    internal abstract Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken token);
    internal abstract Task<IReadOnlyList<DatabaseObject>> ListObjectsAsync(string database, CancellationToken token);
    internal abstract Task<IReadOnlyList<CatalogColumn>> ListColumnsAsync(string database, string? schema, string table,
        CancellationToken token);

    internal virtual Task<IReadOnlyList<CatalogColumn>> ListCompletionColumnsAsync(string database, string? schema, string table,
        CancellationToken token) => ListColumnsAsync(database, schema, table, token);

    internal virtual Task<IReadOnlyList<string>> ListSchemasAsync(string database, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    internal virtual Task<IReadOnlyList<CatalogMemberPath>?> ListMemberPathsAsync(string database, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<CatalogMemberPath>?>(null);

    internal virtual string? QuoteIdentifier(string identifier) => null;
    internal virtual string? QualifiedName(DatabaseObject item) => null;

    internal virtual Task<IReadOnlyList<CatalogMember>> ListTableMembersAsync(DatabaseObject table, CatalogPart part,
        CancellationToken token) => part == CatalogPart.Columns ? ListColumnMembersAsync(table, token) :
        throw new NotSupportedException($"This provider does not expose {part.ToString().ToLowerInvariant()}.");

    internal async Task<IReadOnlyList<CatalogMember>> ListColumnMembersAsync(DatabaseObject table, CancellationToken token)
    {
        var columns = await ListColumnsAsync(table.DatabaseName, table.Schema, table.Name, token).ConfigureAwait(false);
        return columns.Select(column => new CatalogMember(column.Name, CatalogMemberKind.Column, column.Definition)).ToArray();
    }

    internal virtual Task<bool> RequiresUpdateConfirmationAsync(string sql, string version, int firstLine) =>
        Task.FromResult(false);

    internal virtual Task<QuerySummary> ExecuteAsync(IDatabaseSession session, string sql, Func<QueryUpdate, ValueTask> publish,
        CancellationToken token, int defaultSelectLimit, int firstLine) =>
        session.ExecuteAsync(sql, publish, token, defaultSelectLimit);
}
