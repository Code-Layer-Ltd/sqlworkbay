using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

internal sealed class SqlServerProjection(DatabaseObject table, string alias, string?[]? columns)
{
    internal static SqlServerProjection? TryCreate(QuerySpecification? select, string? database)
    {
        if (select?.FromClause?.TableReferences is not [NamedTableReference source] ||
            source.SchemaObject.ServerIdentifier is not null ||
            source.SchemaObject.SchemaIdentifier is not { Value: { Length: > 0 } schema } ||
            source.SchemaObject.BaseIdentifier.Value.StartsWith('#') ||
            (source.SchemaObject.DatabaseIdentifier?.Value ?? database) is not { Length: > 0 } targetDatabase)
        {
            return null;
        }

        string tableName = source.SchemaObject.BaseIdentifier.Value;
        string alias = source.Alias?.Value ?? tableName;
        var target = new DatabaseObject(schema, tableName, DatabaseObjectKind.Table, targetDatabase);
        if (select.SelectElements is [SelectStarExpression])
        {
            return new SqlServerProjection(target, alias, null);
        }
        if (select.SelectElements.Any(element => element is SelectStarExpression))
        {
            return null;
        }

        return new SqlServerProjection(target, alias, select.SelectElements
            .Select(element => (element as SelectScalarExpression)?.Expression is ColumnReferenceExpression
                { MultiPartIdentifier.Identifiers: { Count: > 0 } parts } ? parts[^1].Value : null).ToArray());
    }

    internal IReadOnlyList<ResultColumnOrigin?>? ReadOrigins(string[] names, int count)
    {
        if (columns is not null && columns.Length != count)
        {
            return null;
        }
        return names.Select((name, ordinal) => (columns is null ? name : columns[ordinal]) is { Length: > 0 } column
            ? new ResultColumnOrigin(table.Schema, table.Name, column, alias, table.Database) : null).ToArray();
    }
}
