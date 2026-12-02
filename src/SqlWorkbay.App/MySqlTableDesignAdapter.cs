using SqlWorkbay.Core;
using SqlWorkbay.MySql;

namespace SqlWorkbay.App;

internal sealed class MySqlTableDesignAdapter(MySqlTableDesign design) : ITableDesign
{
    public DatabaseObject Table => design.Table;
    public IReadOnlyList<DesignColumn> Columns { get; } = design.Columns.Select(column => new DesignColumn(column.Name, column.Definition)).ToArray();
    public IReadOnlyList<DesignIndex> Indexes { get; } = design.Indexes.Select(index => new DesignIndex(index.Name, index.Kind, index.Definition)).ToArray();
    public string? PrimaryKey => design.PrimaryKey;
    public IReadOnlyList<string> ColumnTypes => MySqlTableDesign.ColumnTypes;

    public DesignColumnParts ReadColumnParts(DesignColumn column)
    {
        var parts = design.ReadColumnParts(ToMySqlColumn(column)!);
        return new DesignColumnParts(parts.Type, parts.Size, parts.IsNotNull, parts.Attributes);
    }

    public DesignColumn BuildColumn(string name, DesignColumnParts parts)
    {
        var column = design.BuildColumn(name, new MySqlColumnParts(parts.Type, parts.Size, parts.IsNotNull, parts.Attributes));
        return new DesignColumn(column.Name, column.Definition);
    }

    public string BuildCreate(string tableName, IEnumerable<DesignColumn> columns, IEnumerable<string> primaryKey, IEnumerable<DesignIndex> indexes) =>
        design.BuildCreate(tableName, columns.Select(column => ToMySqlColumn(column)!), indexes.Select(index => ToMySqlIndex(index)!), primaryKey);

    public string BuildAlter(IEnumerable<(DesignColumn? Original, DesignColumn? Current)> columns,
        IEnumerable<(DesignIndex? Original, DesignIndex? Current)> indexes) =>
        design.BuildAlter(columns.Select(change => (ToMySqlColumn(change.Original), ToMySqlColumn(change.Current))),
            indexes.Select(change => (ToMySqlIndex(change.Original), ToMySqlIndex(change.Current))));

    private static MySqlColumnDefinition? ToMySqlColumn(DesignColumn? value) =>
        value is null ? null : new MySqlColumnDefinition(value.Name, value.Definition);

    private static MySqlIndexDefinition? ToMySqlIndex(DesignIndex? value) =>
        value is null ? null : new MySqlIndexDefinition(value.Name, value.Kind, value.Definition);
}
