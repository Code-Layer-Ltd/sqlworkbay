using System.Text;
using System.Text.RegularExpressions;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed record MySqlResultChange(MySqlResultEdit Edit, string? Value);

public sealed class MySqlResultUpdate
{
    internal MySqlResultUpdate(string SqlArgument, string ReadBackSqlArgument, IReadOnlyList<MySqlResultChange> ChangesArgument)
    {
        Sql = SqlArgument;
        ReadBackSql = ReadBackSqlArgument;
        Changes = ChangesArgument;
    }

    public string Sql { get; }
    internal string ReadBackSql { get; }
    public IReadOnlyList<MySqlResultChange> Changes { get; }
}

public sealed partial class MySqlResultEdit : IResultEdit
{
    private readonly ResultEditColumn EditColumn;
    private readonly (ResultEditColumn Column, string Value)[] Key;
    private readonly bool UsePlainLiterals;

    private MySqlResultEdit(ResultColumnOrigin TargetArgument, ResultEditColumn Column, string? OriginalValueArgument,
        (ResultEditColumn Column, string Value)[] KeyArgument, bool UsePlainLiteralsArgument)
    {
        Target = TargetArgument;
        EditColumn = Column;
        OriginalValue = OriginalValueArgument;
        Key = KeyArgument;
        UsePlainLiterals = UsePlainLiteralsArgument;
    }

    public ResultColumnOrigin Target { get; }
    public string? OriginalValue { get; }
    public bool AllowsNull => EditColumn.IsNullable;
    public bool AllowsLineBreaks => EditColumn.IsText;

    public string BuildSql(string? Value) => BuildRowUpdate([new MySqlResultChange(this, Value)]).Update;

    public static int CountRows(IEnumerable<MySqlResultChange> Changes) =>
        Changes.Select(Change => Change.Edit).Distinct(RowComparer.Instance).Count();

    public static IReadOnlyList<MySqlResultUpdate> BuildUpdates(IEnumerable<MySqlResultChange> Changes) =>
        Changes.GroupBy(Change => Change.Edit, RowComparer.Instance).Select(Group =>
        {
            var RowChanges = Group.ToArray();
            var (Update, ReadBack) = Group.Key.BuildRowUpdate(RowChanges);
            return new MySqlResultUpdate(Update, ReadBack, Array.AsReadOnly(RowChanges));
        }).ToArray();

    private (string Update, string ReadBack) BuildRowUpdate(MySqlResultChange[] Changes)
    {
        string Table = MySqlStatements.QualifiedName(Target.Schema, Target.Table);
        var Predicates = new List<string>((Key.Length * 2) + Changes.Length);
        foreach (var (KeyColumn, KeyValue) in Key)
        {
            string KeyName = MySqlStatements.QuoteIdentifier(KeyColumn.Name);
            Predicates.Add($"{KeyName} = {Literal(KeyColumn, KeyValue, UsePlainLiterals)}");
            if (KeyColumn.IsText)
            {
                Predicates.Add(OriginalValuePredicate(KeyColumn, KeyValue, UsePlainLiterals));
            }
        }
        string KeyPredicate = string.Join("\r\n  AND ", Predicates);

        var Assignments = new List<string>(Changes.Length);
        foreach (var ColumnChanges in Changes.GroupBy(Change => Change.Edit.Target.Column, StringComparer.Ordinal))
        {
            var Change = ColumnChanges.First();
            var Edit = Change.Edit;
            if (ColumnChanges.Any(Candidate => Candidate.Value != Change.Value || Candidate.Edit.OriginalValue != Edit.OriginalValue))
            {
                throw new InvalidOperationException($"The grid contains conflicting edits for {Edit.Target.Table}.{Edit.Target.Column} on the same row.");
            }
            if (Change.Value is null && !Edit.AllowsNull)
            {
                throw new InvalidOperationException($"{Edit.Target.Column} requires a value.");
            }
            string Column = MySqlStatements.QuoteIdentifier(Edit.Target.Column);
            Assignments.Add($"{Column} = {Literal(Edit.EditColumn, Change.Value, UsePlainLiterals)}");
            Predicates.Add(OriginalValuePredicate(Edit.EditColumn, Edit.OriginalValue, UsePlainLiterals, UseColumnCollation: true));
        }

        string Update = $"UPDATE {Table}\r\nSET {string.Join(",\r\n    ", Assignments)}\r\n" +
            $"WHERE {string.Join("\r\n  AND ", Predicates)}\r\nLIMIT 1;";
        var Columns = Changes.Select(Change => MySqlStatements.QuoteIdentifier(Change.Edit.Target.Column));
        return (Update, $"SELECT {string.Join(", ", Columns)} FROM {Table} WHERE {KeyPredicate} LIMIT 1;");
    }

    internal static MySqlResultEdit Create(ResultColumnOrigin Target, IReadOnlyList<ResultColumnOrigin?> Origins,
        ResultRow Row, int Ordinal, ResultEditMetadata Metadata)
    {
        var ColumnValue = Metadata.Columns.SingleOrDefault(Item => Item.Name == Target.Column);
        if (ColumnValue?.IsSupported != true || ColumnValue.IsGenerated || Metadata.KeyNames.Contains(Target.Column))
        {
            throw new InvalidOperationException("This column cannot be edited in the results grid.");
        }
        if (Row.IsTruncated(Ordinal))
        {
            throw new InvalidOperationException("The selected cell was shortened in the results grid.");
        }
        if (Metadata.KeyNames.Count == 0)
        {
            throw new InvalidOperationException("The source table needs a primary key for result editing.");
        }

        var Key = new List<(ResultEditColumn, string)>(Metadata.KeyNames.Count);
        foreach (var Name in Metadata.KeyNames)
        {
            var KeyColumn = Metadata.Columns.SingleOrDefault(Item => Item.Name == Name);
            int Position = -1;
            for (int Index = 0; Index < Origins.Count; Index++)
            {
                if (Origins[Index] == Target with { Column = Name })
                {
                    Position = Index;
                    break;
                }
            }

            if (KeyColumn?.IsSupported != true || Position < 0 ||
                Row.IsTruncated(Position) || Row[Position] is not { } KeyValue)
            {
                throw new InvalidOperationException("Select the complete primary key from the same table alias to edit this value.");
            }
            Key.Add((KeyColumn, KeyValue));
        }

        return new MySqlResultEdit(Target, ColumnValue, Row[Ordinal], Key.ToArray(), Metadata.UsePlainLiterals);
    }

    internal void VerifyMetadata(ResultEditMetadata Metadata)
    {
        if (!Metadata.KeyNames.SequenceEqual(Key.Select(Item => Item.Column.Name)) ||
            !Metadata.Columns.Contains(EditColumn) || Key.Any(Item => !Metadata.Columns.Contains(Item.Column)))
        {
            throw new InvalidOperationException("The table definition changed. Rerun the query before editing.");
        }
        if (UsePlainLiterals && !Metadata.UsePlainLiterals)
        {
            throw new InvalidOperationException("The session character set changed. Rerun the query before editing.");
        }
    }

    internal static string OriginalValuePredicate(ResultEditColumn Column, string? Value, bool UsePlainLiterals = false,
        bool UseColumnCollation = false)
    {
        string Name = MySqlStatements.QuoteIdentifier(Column.Name);
        string LiteralValue = Literal(Column, Value, UsePlainLiterals);
        if (!Column.IsText || Value is null)
        {
            return $"{Name} <=> {LiteralValue}";
        }

        if (UsePlainLiterals && LiteralValue[0] == '\'')
        {
            if (UseColumnCollation)
            {
                return $"{Name} <=> {LiteralValue}";
            }

            // A binary literal compares bytes directly, so the column and literal must encode the value identically.
            string? CharacterSet = Column.Collation?.Split('_', 2)[0];
            if (CharacterSet is "utf8mb4" or "utf8mb3" or "utf8" ||
                (CharacterSet is "latin1" or "ascii" && Value.All(char.IsAscii)))
            {
                // Explicit collation takes precedence over the column's collation.
                return $"{Name} <=> _binary{LiteralValue} COLLATE `binary`";
            }
        }

        return $"CAST(CONVERT({Name} USING utf8mb4) AS BINARY) <=> CAST({LiteralValue} AS BINARY)";
    }

    internal static string Literal(ResultEditColumn Column, string? Value, bool UsePlainLiterals = false)
    {
        if (Value is null)
        {
            return "NULL";
        }
        if (Column.IsNumeric)
        {
            string Number = Value.Trim();
            if (!NumberPattern().IsMatch(Number) || (Column.TypeName != "decimal" && Number.Contains('.')))
            {
                throw new InvalidOperationException($"Enter a valid {Column.TypeName} value.");
            }
            return Number;
        }

        // Backslashes and control characters use a form that is independent of SQL escape modes.
        if (!Value.Contains('\\') && !Value.Any(char.IsControl))
        {
            Utf8.GetByteCount(Value);
            string Quoted = "'" + Value.Replace("'", "''", StringComparison.Ordinal) + "'";
            return UsePlainLiterals ? Quoted : "_utf8mb4" + Quoted;
        }
        return $"CONVERT(X'{Convert.ToHexString(Utf8.GetBytes(Value))}' USING utf8mb4)";
    }

    private static readonly UTF8Encoding Utf8 = new(false, true);

    [GeneratedRegex(@"\A[+-]?[0-9]+(?:\.[0-9]+)?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex NumberPattern();

    private sealed class RowComparer : IEqualityComparer<MySqlResultEdit>
    {
        internal static RowComparer Instance { get; } = new();

        public bool Equals(MySqlResultEdit? X, MySqlResultEdit? Y) => ReferenceEquals(X, Y) ||
            (X is not null && Y is not null && X.Target.Schema == Y.Target.Schema && X.Target.Table == Y.Target.Table &&
                X.Key.AsSpan().SequenceEqual(Y.Key));

        public int GetHashCode(MySqlResultEdit Edit)
        {
            var Hash = new HashCode();
            Hash.Add(Edit.Target.Schema, StringComparer.Ordinal);
            Hash.Add(Edit.Target.Table, StringComparer.Ordinal);
            foreach (var Key in Edit.Key)
            {
                Hash.Add(Key);
            }
            return Hash.ToHashCode();
        }
    }
}

internal sealed record ResultEditMetadata(IReadOnlyList<ResultEditColumn> Columns, IReadOnlyList<string> KeyNames, bool UsePlainLiterals);

internal sealed record ResultEditColumn(string Name, string Type, bool IsNullable, string Extra, string? Collation, bool HasDefault = false)
{
    internal string TypeName => Type.Split('(', ' ')[0];
    internal bool IsGenerated => Extra.Contains(" GENERATED", StringComparison.OrdinalIgnoreCase) ||
        Extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase);
    internal bool IsText => TypeName is "char" or "varchar" or "tinytext" or "text" or "mediumtext" or "longtext";
    internal bool IsNumeric => TypeName is "tinyint" or "smallint" or "mediumint" or "int" or "bigint" or "decimal";
    internal bool IsSupported => IsNumeric || IsText || TypeName is "date" or "datetime";
}
