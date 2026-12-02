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
    DesignColumnParts ReadColumnParts(DesignColumn Column);
    DesignColumn BuildColumn(string Name, DesignColumnParts Parts);
    string BuildCreate(string TableName, IEnumerable<DesignColumn> Columns, IEnumerable<string> PrimaryKey, IEnumerable<DesignIndex> Indexes);
    string BuildAlter(IEnumerable<(DesignColumn? Original, DesignColumn? Current)> Columns,
        IEnumerable<(DesignIndex? Original, DesignIndex? Current)> Indexes);
}
