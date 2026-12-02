using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

internal sealed class SqlServerProjection(DatabaseObject Table, string Alias, string?[]? Columns)
{
    internal static SqlServerProjection? TryCreate(QuerySpecification? Select, string? Database)
    {
        if (Select?.FromClause?.TableReferences is not [NamedTableReference Source] ||
            Source.SchemaObject.ServerIdentifier is not null ||
            Source.SchemaObject.SchemaIdentifier is not { Value: { Length: > 0 } Schema } ||
            Source.SchemaObject.BaseIdentifier.Value.StartsWith('#') ||
            (Source.SchemaObject.DatabaseIdentifier?.Value ?? Database) is not { Length: > 0 } TargetDatabase)
        {
            return null;
        }

        string TableName = Source.SchemaObject.BaseIdentifier.Value;
        string Alias = Source.Alias?.Value ?? TableName;
        var Target = new DatabaseObject(Schema, TableName, DatabaseObjectKind.Table, TargetDatabase);
        if (Select.SelectElements is [SelectStarExpression])
        {
            return new SqlServerProjection(Target, Alias, null);
        }
        if (Select.SelectElements.Any(Element => Element is SelectStarExpression))
        {
            return null;
        }

        return new SqlServerProjection(Target, Alias, Select.SelectElements
            .Select(Element => (Element as SelectScalarExpression)?.Expression is ColumnReferenceExpression
            { MultiPartIdentifier.Identifiers: { Count: > 0 } Parts } ? Parts[^1].Value : null).ToArray());
    }

    internal IReadOnlyList<ResultColumnOrigin?>? ReadOrigins(string[] Names, int Count)
    {
        if (Columns is not null && Columns.Length != Count)
        {
            return null;
        }
        return Names.Select((Name, Ordinal) => (Columns is null ? Name : Columns[Ordinal]) is { Length: > 0 } Column
            ? new ResultColumnOrigin(Table.Schema, Table.Name, Column, Alias, Table.Database) : null).ToArray();
    }
}
