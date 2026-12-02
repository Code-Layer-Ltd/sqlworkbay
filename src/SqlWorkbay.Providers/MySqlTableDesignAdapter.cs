using SqlWorkbay.Core;
using SqlWorkbay.MySql;

namespace SqlWorkbay.Providers;

internal sealed class MySqlTableDesignAdapter(MySqlTableDesign Design) : ITableDesign
{
    public DatabaseObject Table => Design.Table;
    public IReadOnlyList<DesignColumn> Columns { get; } = Design.Columns.Select(Column => new DesignColumn(Column.Name, Column.Definition)).ToArray();
    public IReadOnlyList<DesignIndex> Indexes { get; } = Design.Indexes.Select(Index => new DesignIndex(Index.Name, Index.Kind, Index.Definition)).ToArray();
    public string? PrimaryKey => Design.PrimaryKey;
    public IReadOnlyList<string> ColumnTypes => MySqlTableDesign.ColumnTypes;

    public DesignColumnParts ReadColumnParts(DesignColumn Column)
    {
        var Parts = Design.ReadColumnParts(ToMySqlColumn(Column)!);
        return new DesignColumnParts(Parts.Type, Parts.Size, Parts.IsNotNull, Parts.Attributes);
    }

    public DesignColumn BuildColumn(string Name, DesignColumnParts Parts)
    {
        var Column = Design.BuildColumn(Name, new MySqlColumnParts(Parts.Type, Parts.Size, Parts.IsNotNull, Parts.Attributes));
        return new DesignColumn(Column.Name, Column.Definition);
    }

    public string BuildCreate(string TableName, IEnumerable<DesignColumn> Columns, IEnumerable<string> PrimaryKey, IEnumerable<DesignIndex> Indexes) =>
        Design.BuildCreate(TableName, Columns.Select(Column => ToMySqlColumn(Column)!), Indexes.Select(Index => ToMySqlIndex(Index)!), PrimaryKey);

    public string BuildAlter(IEnumerable<(DesignColumn? Original, DesignColumn? Current)> Columns,
        IEnumerable<(DesignIndex? Original, DesignIndex? Current)> Indexes) =>
        Design.BuildAlter(Columns.Select(Change => (ToMySqlColumn(Change.Original), ToMySqlColumn(Change.Current))),
            Indexes.Select(Change => (ToMySqlIndex(Change.Original), ToMySqlIndex(Change.Current))));

    private static MySqlColumnDefinition? ToMySqlColumn(DesignColumn? Value) =>
        Value is null ? null : new MySqlColumnDefinition(Value.Name, Value.Definition);

    private static MySqlIndexDefinition? ToMySqlIndex(DesignIndex? Value) =>
        Value is null ? null : new MySqlIndexDefinition(Value.Name, Value.Kind, Value.Definition);
}
