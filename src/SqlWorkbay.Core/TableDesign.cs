namespace SqlWorkbay.Core;

public sealed record DesignColumn(string Name, string Definition);
public sealed record DesignIndex(string Name, string Kind, string Definition);
public sealed record DesignColumnParts(string Type, string Size, bool IsNotNull, string Attributes);

public interface ITableDesign
{
    DatabaseObject Table { get; }
    IReadOnlyList<DesignColumn> Columns { get; }
    IReadOnlyList<DesignIndex> Indexes { get; }
    string? PrimaryKey { get; }
    IReadOnlyList<string> ColumnTypes { get; }
    bool IsNewTable => Table.Name.Length == 0;
    DesignColumnParts ReadColumnParts(DesignColumn column);
    DesignColumn BuildColumn(string name, DesignColumnParts parts);
    string BuildCreate(string tableName, IEnumerable<DesignColumn> columns, IEnumerable<string> primaryKey, IEnumerable<DesignIndex> indexes);
    string BuildAlter(IEnumerable<(DesignColumn? Original, DesignColumn? Current)> columns,
        IEnumerable<(DesignIndex? Original, DesignIndex? Current)> indexes);
}
