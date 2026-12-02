using System.Text;
using System.Text.RegularExpressions;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed record MySqlResultChange(MySqlResultEdit Edit, string? Value);

public sealed class MySqlResultUpdate
{
    internal MySqlResultUpdate(string sql, string readBackSql, IReadOnlyList<MySqlResultChange> changes)
    {
        Sql = sql;
        ReadBackSql = readBackSql;
        Changes = changes;
    }

    public string Sql { get; }
    internal string ReadBackSql { get; }
    public IReadOnlyList<MySqlResultChange> Changes { get; }
}

public sealed partial class MySqlResultEdit : IResultEdit
{
    private readonly ResultEditColumn _column;
    private readonly (ResultEditColumn Column, string Value)[] _key;

    private MySqlResultEdit(ResultColumnOrigin target, ResultEditColumn column, string? originalValue,
        (ResultEditColumn Column, string Value)[] key)
    {
        Target = target;
        _column = column;
        OriginalValue = originalValue;
        _key = key;
    }

    public ResultColumnOrigin Target { get; }
    public string? OriginalValue { get; }
    public bool AllowsNull => _column.IsNullable;

    public string BuildSql(string? value) => BuildRowUpdate([new MySqlResultChange(this, value)]).Update;

    public static int CountRows(IEnumerable<MySqlResultChange> changes) =>
        changes.Select(change => change.Edit).Distinct(RowComparer.Instance).Count();

    public static IReadOnlyList<MySqlResultUpdate> BuildUpdates(IEnumerable<MySqlResultChange> changes) =>
        changes.GroupBy(change => change.Edit, RowComparer.Instance).Select(group =>
        {
            var rowChanges = Array.AsReadOnly(group.ToArray());
            var (update, readBack) = group.Key.BuildRowUpdate(rowChanges);
            return new MySqlResultUpdate(update, readBack, rowChanges);
        }).ToArray();

    private (string Update, string ReadBack) BuildRowUpdate(IReadOnlyList<MySqlResultChange> changes)
    {
        string table = MySqlStatements.QualifiedName(Target.Schema, Target.Table);
        var predicates = new List<string>(_key.Length * 2 + changes.Count);
        foreach (var (keyColumn, keyValue) in _key)
        {
            string keyName = MySqlStatements.QuoteIdentifier(keyColumn.Name);
            predicates.Add($"{keyName} = {Literal(keyColumn, keyValue)}");
            if (keyColumn.IsText)
            {
                predicates.Add(OriginalValuePredicate(keyColumn, keyValue));
            }
        }
        string keyPredicate = string.Join("\r\n  AND ", predicates);

        var assignments = new List<string>(changes.Count);
        foreach (var columnChanges in changes.GroupBy(change => change.Edit.Target.Column, StringComparer.Ordinal))
        {
            var change = columnChanges.First();
            var edit = change.Edit;
            if (columnChanges.Any(candidate => candidate.Value != change.Value || candidate.Edit.OriginalValue != edit.OriginalValue))
            {
                throw new InvalidOperationException($"The grid contains conflicting edits for {edit.Target.Table}.{edit.Target.Column} on the same row.");
            }
            if (change.Value is null && !edit.AllowsNull)
            {
                throw new InvalidOperationException($"{edit.Target.Column} requires a value.");
            }
            string column = MySqlStatements.QuoteIdentifier(edit.Target.Column);
            assignments.Add($"{column} = {Literal(edit._column, change.Value)}");
            predicates.Add(OriginalValuePredicate(edit._column, edit.OriginalValue));
        }

        string update = $"UPDATE {table}\r\nSET {string.Join(",\r\n    ", assignments)}\r\n" +
            $"WHERE {string.Join("\r\n  AND ", predicates)}\r\nLIMIT 1;";
        var columns = changes.Select(change => MySqlStatements.QuoteIdentifier(change.Edit.Target.Column));
        return (update, $"SELECT {string.Join(", ", columns)} FROM {table} WHERE {keyPredicate} LIMIT 1;");
    }

    internal static MySqlResultEdit Create(ResultColumnOrigin target, IReadOnlyList<ResultColumnOrigin?> origins,
        ResultRow row, int ordinal, ResultEditMetadata metadata)
    {
        var column = metadata.Columns.SingleOrDefault(item => item.Name == target.Column);
        if (column is null || !column.IsSupported || column.IsGenerated || metadata.KeyNames.Contains(target.Column))
        {
            throw new InvalidOperationException("This column cannot be edited in the results grid.");
        }
        if (row.IsTruncated(ordinal))
        {
            throw new InvalidOperationException("The selected cell was shortened in the results grid.");
        }
        if (metadata.KeyNames.Count == 0)
        {
            throw new InvalidOperationException("The source table needs a primary key for result editing.");
        }

        var key = new List<(ResultEditColumn, string)>(metadata.KeyNames.Count);
        foreach (var name in metadata.KeyNames)
        {
            var keyColumn = metadata.Columns.SingleOrDefault(item => item.Name == name);
            int position = -1;
            for (int index = 0; index < origins.Count; index++)
            {
                if (origins[index] == target with { Column = name })
                {
                    position = index;
                    break;
                }
            }

            if (keyColumn is null || !keyColumn.IsSupported || position < 0 ||
                row.IsTruncated(position) || row[position] is not { } keyValue)
            {
                throw new InvalidOperationException("Select the complete primary key from the same table alias to edit this value.");
            }
            key.Add((keyColumn, keyValue));
        }

        return new MySqlResultEdit(target, column, row[ordinal], key.ToArray());
    }

    internal void VerifyMetadata(ResultEditMetadata metadata)
    {
        if (!metadata.KeyNames.SequenceEqual(_key.Select(item => item.Column.Name)) ||
            !metadata.Columns.Contains(_column) || _key.Any(item => !metadata.Columns.Contains(item.Column)))
        {
            throw new InvalidOperationException("The table definition changed. Rerun the query before editing.");
        }
    }

    private static string OriginalValuePredicate(ResultEditColumn column, string? value)
    {
        string name = MySqlStatements.QuoteIdentifier(column.Name);
        string literal = Literal(column, value);
        return column.IsText && value is not null
            ? $"CAST(CONVERT({name} USING utf8mb4) AS BINARY) <=> CAST({literal} AS BINARY)"
            : $"{name} <=> {literal}";
    }

    private static string Literal(ResultEditColumn column, string? value)
    {
        if (value is null)
        {
            return "NULL";
        }
        if (column.IsNumeric)
        {
            string number = value.Trim();
            if (!NumberPattern().IsMatch(number) || (column.TypeName != "decimal" && number.Contains('.')))
            {
                throw new InvalidOperationException($"Enter a valid {column.TypeName} value.");
            }
            return number;
        }

        // Backslashes and control characters use a form that is independent of SQL escape modes.
        if (!value.Contains('\\') && !value.Any(char.IsControl))
        {
            Utf8.GetByteCount(value);
            return "_utf8mb4'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        }
        return $"CONVERT(X'{Convert.ToHexString(Utf8.GetBytes(value))}' USING utf8mb4)";
    }

    private static readonly UTF8Encoding Utf8 = new(false, true);

    [GeneratedRegex(@"\A[+-]?[0-9]+(?:\.[0-9]+)?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex NumberPattern();

    private sealed class RowComparer : IEqualityComparer<MySqlResultEdit>
    {
        internal static RowComparer Instance { get; } = new();

        public bool Equals(MySqlResultEdit? x, MySqlResultEdit? y) => ReferenceEquals(x, y) ||
            (x is not null && y is not null && x.Target.Schema == y.Target.Schema && x.Target.Table == y.Target.Table &&
                x._key.AsSpan().SequenceEqual(y._key));

        public int GetHashCode(MySqlResultEdit edit)
        {
            var hash = new HashCode();
            hash.Add(edit.Target.Schema, StringComparer.Ordinal);
            hash.Add(edit.Target.Table, StringComparer.Ordinal);
            foreach (var key in edit._key)
            {
                hash.Add(key);
            }
            return hash.ToHashCode();
        }
    }
}

internal sealed record ResultEditMetadata(IReadOnlyList<ResultEditColumn> Columns, IReadOnlyList<string> KeyNames);

internal sealed record ResultEditColumn(string Name, string Type, bool IsNullable, string Extra, string? Collation)
{
    internal string TypeName => Type.Split('(', ' ')[0];
    internal bool IsGenerated => Extra.Contains(" GENERATED", StringComparison.OrdinalIgnoreCase) ||
        Extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase);
    internal bool IsText => TypeName is "char" or "varchar" or "tinytext" or "text" or "mediumtext" or "longtext";
    internal bool IsNumeric => TypeName is "tinyint" or "smallint" or "mediumint" or "int" or "bigint" or "decimal";
    internal bool IsSupported => IsNumeric || IsText || TypeName is "date" or "datetime";
}
