using System.Text;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed record MySqlColumnDefinition(string Name, string Definition);
public sealed record MySqlIndexDefinition(string Name, string Kind, string Definition);

public sealed partial class MySqlTableDesign
{
    private static readonly string[] IndexKinds = ["INDEX", "UNIQUE", "FULLTEXT", "SPATIAL"];
    private static readonly string[] KeyPrefixes = ["KEY ", "UNIQUE KEY ", "FULLTEXT KEY ", "SPATIAL KEY "];
    private readonly bool _backslashEscapes;
    private readonly bool _ansiQuotes;

    private MySqlTableDesign(DatabaseObject table, bool backslashEscapes, bool ansiQuotes,
        IReadOnlyList<MySqlColumnDefinition> columns, IReadOnlyList<MySqlIndexDefinition> indexes, string? primaryKey)
    {
        Table = table;
        _backslashEscapes = backslashEscapes;
        _ansiQuotes = ansiQuotes;
        Columns = columns;
        Indexes = indexes;
        PrimaryKey = primaryKey;
    }

    public DatabaseObject Table { get; }
    public IReadOnlyList<MySqlColumnDefinition> Columns { get; }
    public IReadOnlyList<MySqlIndexDefinition> Indexes { get; }
    public string? PrimaryKey { get; }
    public bool IsNewTable => Table.Name.Length == 0;

    public static MySqlTableDesign ForNewTable(string schema, string sqlMode = "")
    {
        string[] modes = sqlMode.Split(',');
        return new MySqlTableDesign(new DatabaseObject(schema, "", DatabaseObjectKind.Table),
            !modes.Contains("NO_BACKSLASH_ESCAPES"), modes.Contains("ANSI_QUOTES"), [], [], null);
    }

    public string BuildCreate(string tableName, IEnumerable<MySqlColumnDefinition> columns,
        IEnumerable<MySqlIndexDefinition> indexes, IEnumerable<string> primaryKey)
    {
        ValidateIdentifier(tableName, "table");
        var definitions = new List<string>();
        var columnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            ValidateName(column.Name, columnNames, "column");
            ValidateDefinition(column.Definition, $"column {column.Name}");
            definitions.Add($"{MySqlStatements.QuoteIdentifier(column.Name)} {column.Definition}");
        }
        if (columnNames.Count == 0)
        {
            throw new InvalidOperationException("A table needs at least one column.");
        }

        var keyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keyColumns = new List<string>();
        foreach (string column in primaryKey)
        {
            if (!columnNames.Contains(column) || !keyNames.Add(column))
            {
                throw new InvalidOperationException("The primary key must name distinct columns in the new table.");
            }
            keyColumns.Add(MySqlStatements.QuoteIdentifier(column));
        }
        if (keyColumns.Count > 0)
        {
            definitions.Add($"PRIMARY KEY ({string.Join(", ", keyColumns)})");
        }

        var indexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PRIMARY" };
        foreach (var index in indexes)
        {
            ValidateName(index.Name, indexNames, "index");
            definitions.Add(FormatIndex(index));
        }

        return $"CREATE TABLE {MySqlStatements.QualifiedName(Table.Schema, tableName)} (\r\n" +
            $"    {string.Join(",\r\n    ", definitions)}\r\n);";
    }

    internal static MySqlTableDesign Parse(DatabaseObject table, string createSql, string sqlMode)
    {
        string[] modes = sqlMode.Split(',');
        bool backslashEscapes = !modes.Contains("NO_BACKSLASH_ESCAPES");
        bool ansiQuotes = modes.Contains("ANSI_QUOTES");
        var columns = new List<MySqlColumnDefinition>();
        var indexes = new List<MySqlIndexDefinition>();
        string? primaryKey = null;
        int depth = 0;
        int start = -1;
        foreach (var (position, symbol) in Punctuation(createSql, backslashEscapes, ansiQuotes))
        {
            if (symbol == '(' && depth++ == 0)
            {
                start = position + 1;
            }
            if ((symbol == ',' && depth == 1) || (symbol == ')' && --depth == 0))
            {
                string clause = createSql[start..position].Trim();
                if (ReadIdentifier(clause, out string name, out string definition))
                {
                    columns.Add(new MySqlColumnDefinition(name, definition));
                }
                else if (clause.StartsWith("PRIMARY KEY ", StringComparison.Ordinal))
                {
                    primaryKey = clause;
                }
                else
                {
                    for (int index = 0; index < KeyPrefixes.Length; index++)
                    {
                        string prefix = KeyPrefixes[index];
                        if (clause.StartsWith(prefix, StringComparison.Ordinal) &&
                            ReadIdentifier(clause[prefix.Length..], out name, out definition))
                        {
                            indexes.Add(new MySqlIndexDefinition(name, IndexKinds[index], definition));
                            break;
                        }
                    }
                }
                start = position + 1;
                if (symbol == ')')
                {
                    break;
                }
            }
        }

        if (depth != 0 || columns.Count == 0)
        {
            throw new InvalidOperationException("MySQL did not return a usable table definition.");
        }
        return new MySqlTableDesign(table, backslashEscapes, ansiQuotes, columns, indexes, primaryKey);
    }

    public string BuildAlter(
        IEnumerable<(MySqlColumnDefinition? Original, MySqlColumnDefinition? Current)> columns,
        IEnumerable<(MySqlIndexDefinition? Original, MySqlIndexDefinition? Current)> indexes)
    {
        var columnClauses = new List<string>();
        var indexRemovals = new List<string>();
        var indexAdditions = new List<string>();
        var columnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PRIMARY" };
        foreach (var (original, current) in columns)
        {
            if (current is null)
            {
                if (original is not null)
                {
                    columnClauses.Add($"DROP COLUMN {MySqlStatements.QuoteIdentifier(original.Name)}");
                }
                continue;
            }

            ValidateName(current.Name, columnNames, "column");
            if (original == current)
            {
                continue;
            }

            ValidateDefinition(current.Definition, $"column {current.Name}");
            string name = MySqlStatements.QuoteIdentifier(current.Name);
            string clause = original is null ? $"ADD COLUMN {name}" :
                original.Name == current.Name ? $"MODIFY COLUMN {name}" :
                $"CHANGE COLUMN {MySqlStatements.QuoteIdentifier(original.Name)} {name}";
            columnClauses.Add($"{clause} {current.Definition}");
        }

        if (columnNames.Count == 0)
        {
            throw new InvalidOperationException("A table needs at least one column.");
        }

        foreach (var (original, current) in indexes)
        {
            if (current is not null)
            {
                ValidateName(current.Name, indexNames, "index");
            }
            if (original == current)
            {
                continue;
            }

            if (original is not null)
            {
                indexRemovals.Add($"DROP INDEX {MySqlStatements.QuoteIdentifier(original.Name)}");
            }
            if (current is not null)
            {
                indexAdditions.Add($"ADD {FormatIndex(current)}");
            }
        }

        // Drop replaced indexes before changing the columns they refer to.
        var clauses = indexRemovals.Concat(columnClauses).Concat(indexAdditions).ToArray();
        return clauses.Length == 0 ? "" :
            $"ALTER TABLE {MySqlStatements.QualifiedName(Table.Schema, Table.Name)}\r\n    {string.Join(",\r\n    ", clauses)};";
    }

    private static void ValidateName(string name, HashSet<string> names, string kind)
    {
        ValidateIdentifier(name, kind);
        if (!names.Add(name))
        {
            throw new InvalidOperationException($"The {kind} name {name} is already in use.");
        }
    }

    private static void ValidateIdentifier(string name, string kind)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64 || name.Contains('\0'))
        {
            throw new InvalidOperationException($"Enter a valid {kind} name of 1–64 characters.");
        }
    }

    private string FormatIndex(MySqlIndexDefinition index)
    {
        string kind = index.Kind.Trim().ToUpperInvariant();
        if (!IndexKinds.Contains(kind) || !index.Definition.TrimStart().StartsWith('('))
        {
            throw new InvalidOperationException($"Specify INDEX, UNIQUE, FULLTEXT, or SPATIAL and a parenthesized definition for {index.Name}.");
        }

        ValidateDefinition(index.Definition, $"index {index.Name}");
        string name = MySqlStatements.QuoteIdentifier(index.Name);
        string prefix = kind == "INDEX" ? "INDEX" : $"{kind} INDEX";
        return $"{prefix} {name} {index.Definition}";
    }

    private void ValidateDefinition(string definition, string description)
    {
        int depth = 0;
        foreach (var (_, symbol) in Punctuation(definition, _backslashEscapes, _ansiQuotes))
        {
            if (symbol == '(')
            {
                depth++;
            }
            if (symbol == ';' || (symbol == ',' && depth == 0) || (symbol == ')' && --depth < 0))
            {
                throw new InvalidOperationException($"Enter a single definition for {description}.");
            }
        }
        if (depth != 0 || string.IsNullOrWhiteSpace(definition))
        {
            throw new InvalidOperationException($"Complete the definition for {description}.");
        }
    }

    private static bool ReadIdentifier(string clause, out string name, out string definition)
    {
        name = definition = "";
        if (clause.Length == 0 || clause[0] is not ('\u0060' or '"'))
        {
            return false;
        }
        char quote = clause[0];
        var identifier = new StringBuilder();
        for (int index = 1; index < clause.Length; index++)
        {
            char character = clause[index];
            if (character == quote)
            {
                if (index + 1 == clause.Length || clause[index + 1] != quote)
                {
                    name = identifier.ToString();
                    definition = clause[(index + 1)..].Trim();
                    return true;
                }
                index++;
            }
            identifier.Append(character);
        }
        return false;
    }

    private static IEnumerable<(int Index, char Symbol)> Punctuation(string sql, bool backslashEscapes, bool ansiQuotes)
    {
        for (int index = 0; index < sql.Length; index++)
        {
            char current = sql[index];
            if (current is '\u0060' or '"' or '\'')
            {
                bool stringLiteral = current == '\'' || current == '"' && !ansiQuotes;
                int start = index++;
                while (index < sql.Length)
                {
                    if (sql[index] == '\\' && stringLiteral && backslashEscapes)
                    {
                        index += 2;
                    }
                    else if (sql[index] != current)
                    {
                        index++;
                    }
                    else if (index + 1 < sql.Length && sql[index + 1] == current)
                    {
                        index += 2;
                    }
                    else
                    {
                        break;
                    }
                }
                if (index >= sql.Length)
                {
                    throw new InvalidOperationException($"Close the quote at character {start + 1}.");
                }
            }
            else if (current == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                int end = sql.IndexOf("*/", index + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    throw new InvalidOperationException("Close the SQL comment.");
                }
                index = end + 1;
            }
            else if (current is '(' or ')' or ',' or ';')
            {
                yield return (index, current);
            }
        }
    }
}
