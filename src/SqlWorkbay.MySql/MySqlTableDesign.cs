using System.Text;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed record MySqlColumnDefinition(string Name, string Definition);
public sealed record MySqlIndexDefinition(string Name, string Kind, string Definition);

public sealed partial class MySqlTableDesign
{
    private static readonly string[] IndexKinds = ["INDEX", "UNIQUE", "FULLTEXT", "SPATIAL"];
    private static readonly string[] KeyPrefixes = ["KEY ", "UNIQUE KEY ", "FULLTEXT KEY ", "SPATIAL KEY "];
    private readonly bool BackslashEscapes;
    private readonly bool AnsiQuotes;

    private MySqlTableDesign(DatabaseObject TableArgument, bool BackslashEscapesArgument, bool AnsiQuotesArgument,
        IReadOnlyList<MySqlColumnDefinition> ColumnsArgument, IReadOnlyList<MySqlIndexDefinition> IndexesArgument, string? PrimaryKeyArgument)
    {
        Table = TableArgument;
        BackslashEscapes = BackslashEscapesArgument;
        AnsiQuotes = AnsiQuotesArgument;
        Columns = ColumnsArgument;
        Indexes = IndexesArgument;
        PrimaryKey = PrimaryKeyArgument;
    }

    public DatabaseObject Table { get; }
    public IReadOnlyList<MySqlColumnDefinition> Columns { get; }
    public IReadOnlyList<MySqlIndexDefinition> Indexes { get; }
    public string? PrimaryKey { get; }
    public bool IsNewTable => Table.Name.Length == 0;

    public static MySqlTableDesign ForNewTable(string Schema, string SqlMode = "")
    {
        string[] Modes = SqlMode.Split(',');
        return new MySqlTableDesign(new DatabaseObject(Schema, "", DatabaseObjectKind.Table),
            !Modes.Contains("NO_BACKSLASH_ESCAPES"), Modes.Contains("ANSI_QUOTES"), [], [], null);
    }

    public string BuildCreate(string TableName, IEnumerable<MySqlColumnDefinition> Columns,
        IEnumerable<MySqlIndexDefinition> Indexes, IEnumerable<string> PrimaryKey)
    {
        ValidateIdentifier(TableName, "table");
        var Definitions = new List<string>();
        var ColumnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var Column in Columns)
        {
            ValidateName(Column.Name, ColumnNames, "column");
            ValidateDefinition(Column.Definition, $"column {Column.Name}");
            Definitions.Add($"{MySqlStatements.QuoteIdentifier(Column.Name)} {Column.Definition}");
        }
        if (ColumnNames.Count == 0)
        {
            throw new InvalidOperationException("A table needs at least one column.");
        }

        var KeyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var KeyColumns = new List<string>();
        foreach (string Column in PrimaryKey)
        {
            if (!ColumnNames.Contains(Column) || !KeyNames.Add(Column))
            {
                throw new InvalidOperationException("The primary key must name distinct columns in the new table.");
            }
            KeyColumns.Add(MySqlStatements.QuoteIdentifier(Column));
        }
        if (KeyColumns.Count > 0)
        {
            Definitions.Add($"PRIMARY KEY ({string.Join(", ", KeyColumns)})");
        }

        var IndexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PRIMARY" };
        foreach (var Index in Indexes)
        {
            ValidateName(Index.Name, IndexNames, "index");
            Definitions.Add(FormatIndex(Index));
        }

        return $"CREATE TABLE {MySqlStatements.QualifiedName(Table.Schema, TableName)} (\r\n" +
            $"    {string.Join(",\r\n    ", Definitions)}\r\n);";
    }

    internal static MySqlTableDesign Parse(DatabaseObject Table, string CreateSql, string SqlMode)
    {
        string[] Modes = SqlMode.Split(',');
        bool BackslashEscapes = !Modes.Contains("NO_BACKSLASH_ESCAPES");
        bool AnsiQuotes = Modes.Contains("ANSI_QUOTES");
        var Columns = new List<MySqlColumnDefinition>();
        var Indexes = new List<MySqlIndexDefinition>();
        string? PrimaryKey = null;
        int Depth = 0;
        int Start = -1;
        foreach (var (Position, Symbol) in Punctuation(CreateSql, BackslashEscapes, AnsiQuotes))
        {
            if (Symbol == '(' && Depth++ == 0)
            {
                Start = Position + 1;
            }
            if ((Symbol == ',' && Depth == 1) || (Symbol == ')' && --Depth == 0))
            {
                string Clause = CreateSql[Start..Position].Trim();
                if (ReadIdentifier(Clause, out string Name, out string Definition))
                {
                    Columns.Add(new MySqlColumnDefinition(Name, Definition));
                }
                else if (Clause.StartsWith("PRIMARY KEY ", StringComparison.Ordinal))
                {
                    PrimaryKey = Clause;
                }
                else
                {
                    for (int Index = 0; Index < KeyPrefixes.Length; Index++)
                    {
                        string Prefix = KeyPrefixes[Index];
                        if (Clause.StartsWith(Prefix, StringComparison.Ordinal) &&
                            ReadIdentifier(Clause[Prefix.Length..], out Name, out Definition))
                        {
                            Indexes.Add(new MySqlIndexDefinition(Name, IndexKinds[Index], Definition));
                            break;
                        }
                    }
                }
                Start = Position + 1;
                if (Symbol == ')')
                {
                    break;
                }
            }
        }

        if (Depth != 0 || Columns.Count == 0)
        {
            throw new InvalidOperationException("MySQL did not return a usable table definition.");
        }
        return new MySqlTableDesign(Table, BackslashEscapes, AnsiQuotes, Columns, Indexes, PrimaryKey);
    }

    internal static (string Create, IReadOnlyList<string> ForeignKeys) SplitForeignKeys(DatabaseObject Table, string CreateSql, string SqlMode)
    {
        string[] Modes = SqlMode.Split(',');
        var Clauses = new List<string>();
        var ForeignKeys = new List<string>();
        int Depth = 0;
        int Start = -1;
        int Open = -1;
        foreach (var (Position, Symbol) in Punctuation(CreateSql, !Modes.Contains("NO_BACKSLASH_ESCAPES"), Modes.Contains("ANSI_QUOTES")))
        {
            if (Symbol == '(' && Depth++ == 0)
            {
                Open = Position;
                Start = Position + 1;
            }
            if ((Symbol == ',' && Depth == 1) || (Symbol == ')' && --Depth == 0))
            {
                string Clause = CreateSql[Start..Position].Trim();
                string Definition = Clause.StartsWith("CONSTRAINT ", StringComparison.OrdinalIgnoreCase) &&
                    ReadIdentifier(Clause["CONSTRAINT ".Length..].TrimStart(), out _, out string Constraint) ? Constraint : Clause;
                if (Definition.StartsWith("FOREIGN KEY ", StringComparison.OrdinalIgnoreCase))
                {
                    ForeignKeys.Add($"ALTER TABLE {MySqlStatements.QuoteIdentifier(Table.Name)} ADD {Clause};");
                }
                else
                {
                    Clauses.Add(Clause);
                }
                Start = Position + 1;
                if (Symbol == ')')
                {
                    return ForeignKeys.Count == 0 ? (CreateSql, []) :
                        (CreateSql[..(Open + 1)] + "\n    " + string.Join(",\n    ", Clauses) + "\n" + CreateSql[Position..], ForeignKeys);
                }
            }
        }
        throw new InvalidOperationException($"MySQL did not return a usable table definition for {Table.Name}.");
    }

    internal string ScriptIndexCreate(string Name)
    {
        string Target = MySqlStatements.QualifiedName(Table.Schema, Table.Name);
        if (Name == "PRIMARY" && PrimaryKey is { } Key)
        {
            return $"ALTER TABLE {Target} ADD {Key};";
        }

        var Index = Indexes.FirstOrDefault(Index => Index.Name == Name);
        int Columns = Index?.Definition.IndexOf('(') ?? -1;
        if (Index is null || Columns < 0)
        {
            throw new InvalidOperationException($"The definition of index {Name} is unavailable.");
        }

        string Kind = Index.Kind == "INDEX" ? "INDEX" : Index.Kind + " INDEX";
        string Method = Index.Definition[..Columns].Trim();
        return $"CREATE {Kind} {MySqlStatements.QuoteIdentifier(Index.Name)}" +
            (Method.Length == 0 ? "" : $" {Method}") + $" ON {Target} {Index.Definition[Columns..]};";
    }

    public string BuildAlter(
        IEnumerable<(MySqlColumnDefinition? Original, MySqlColumnDefinition? Current)> Columns,
        IEnumerable<(MySqlIndexDefinition? Original, MySqlIndexDefinition? Current)> Indexes)
    {
        var ColumnClauses = new List<string>();
        var IndexRemovals = new List<string>();
        var IndexAdditions = new List<string>();
        var ColumnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var IndexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PRIMARY" };
        foreach (var (Original, Current) in Columns)
        {
            if (Current is null)
            {
                if (Original is not null)
                {
                    ColumnClauses.Add($"DROP COLUMN {MySqlStatements.QuoteIdentifier(Original.Name)}");
                }
                continue;
            }

            ValidateName(Current.Name, ColumnNames, "column");
            if (Original == Current)
            {
                continue;
            }

            ValidateDefinition(Current.Definition, $"column {Current.Name}");
            string Name = MySqlStatements.QuoteIdentifier(Current.Name);
            string Clause = Original is null ? $"ADD COLUMN {Name}" :
                Original.Name == Current.Name ? $"MODIFY COLUMN {Name}" :
                $"CHANGE COLUMN {MySqlStatements.QuoteIdentifier(Original.Name)} {Name}";
            ColumnClauses.Add($"{Clause} {Current.Definition}");
        }

        if (ColumnNames.Count == 0)
        {
            throw new InvalidOperationException("A table needs at least one column.");
        }

        foreach (var (Original, Current) in Indexes)
        {
            if (Current is not null)
            {
                ValidateName(Current.Name, IndexNames, "index");
            }
            if (Original == Current)
            {
                continue;
            }

            if (Original is not null)
            {
                IndexRemovals.Add($"DROP INDEX {MySqlStatements.QuoteIdentifier(Original.Name)}");
            }
            if (Current is not null)
            {
                IndexAdditions.Add($"ADD {FormatIndex(Current)}");
            }
        }

        // Drop replaced indexes before changing the columns they refer to.
        var Clauses = IndexRemovals.Concat(ColumnClauses).Concat(IndexAdditions).ToArray();
        return Clauses.Length == 0 ? "" :
            $"ALTER TABLE {MySqlStatements.QualifiedName(Table.Schema, Table.Name)}\r\n    {string.Join(",\r\n    ", Clauses)};";
    }

    private static void ValidateName(string Name, HashSet<string> Names, string Kind)
    {
        ValidateIdentifier(Name, Kind);
        if (!Names.Add(Name))
        {
            throw new InvalidOperationException($"The {Kind} name {Name} is already in use.");
        }
    }

    private static void ValidateIdentifier(string Name, string Kind)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 64 || Name.Contains('\0'))
        {
            throw new InvalidOperationException($"Enter a valid {Kind} name of 1–64 characters.");
        }
    }

    private string FormatIndex(MySqlIndexDefinition Index)
    {
        string Kind = Index.Kind.Trim().ToUpperInvariant();
        if (!IndexKinds.Contains(Kind) || !Index.Definition.TrimStart().StartsWith('('))
        {
            throw new InvalidOperationException($"Specify INDEX, UNIQUE, FULLTEXT, or SPATIAL and a parenthesized definition for {Index.Name}.");
        }

        ValidateDefinition(Index.Definition, $"index {Index.Name}");
        string Name = MySqlStatements.QuoteIdentifier(Index.Name);
        string Prefix = Kind == "INDEX" ? "INDEX" : $"{Kind} INDEX";
        return $"{Prefix} {Name} {Index.Definition}";
    }

    private void ValidateDefinition(string Definition, string Description)
    {
        int Depth = 0;
        foreach (var (_, Symbol) in Punctuation(Definition, BackslashEscapes, AnsiQuotes))
        {
            if (Symbol == '(')
            {
                Depth++;
            }
            if (Symbol == ';' || (Symbol == ',' && Depth == 0) || (Symbol == ')' && --Depth < 0))
            {
                throw new InvalidOperationException($"Enter a single definition for {Description}.");
            }
        }
        if (Depth != 0 || string.IsNullOrWhiteSpace(Definition))
        {
            throw new InvalidOperationException($"Complete the definition for {Description}.");
        }
    }

    private static bool ReadIdentifier(string Clause, out string Name, out string Definition)
    {
        Name = Definition = "";
        if (Clause.Length == 0 || Clause[0] is not ('\u0060' or '"'))
        {
            return false;
        }
        char Quote = Clause[0];
        var Identifier = new StringBuilder();
        for (int Index = 1; Index < Clause.Length; Index++)
        {
            char Character = Clause[Index];
            if (Character == Quote)
            {
                if (Index + 1 == Clause.Length || Clause[Index + 1] != Quote)
                {
                    Name = Identifier.ToString();
                    Definition = Clause[(Index + 1)..].Trim();
                    return true;
                }
                Index++;
            }
            Identifier.Append(Character);
        }
        return false;
    }

    private static IEnumerable<(int Index, char Symbol)> Punctuation(string Sql, bool BackslashEscapes, bool AnsiQuotes)
    {
        for (int Index = 0; Index < Sql.Length; Index++)
        {
            char Current = Sql[Index];
            if (Current is '\u0060' or '"' or '\'')
            {
                bool StringLiteral = Current == '\'' || (Current == '"' && !AnsiQuotes);
                int Start = Index++;
                while (Index < Sql.Length)
                {
                    if (Sql[Index] == '\\' && StringLiteral && BackslashEscapes)
                    {
                        Index += 2;
                    }
                    else if (Sql[Index] != Current)
                    {
                        Index++;
                    }
                    else if (Index + 1 < Sql.Length && Sql[Index + 1] == Current)
                    {
                        Index += 2;
                    }
                    else
                    {
                        break;
                    }
                }
                if (Index >= Sql.Length)
                {
                    throw new InvalidOperationException($"Close the quote at character {Start + 1}.");
                }
            }
            else if (Current == '/' && Index + 1 < Sql.Length && Sql[Index + 1] == '*')
            {
                int End = Sql.IndexOf("*/", Index + 2, StringComparison.Ordinal);
                if (End < 0)
                {
                    throw new InvalidOperationException("Close the SQL comment.");
                }
                Index = End + 1;
            }
            else if (Current is '(' or ')' or ',' or ';')
            {
                yield return (Index, Current);
            }
        }
    }
}
