namespace SqlWorkbay.MySql;

public sealed record MySqlColumnParts(string Type, string Size, bool IsNotNull, string Attributes);

public sealed partial class MySqlTableDesign
{
    public static IReadOnlyList<string> ColumnTypes { get; } = Array.AsReadOnly(new[]
    {
        "TINYINT", "SMALLINT", "MEDIUMINT", "INT", "INTEGER", "BIGINT", "DECIMAL", "NUMERIC",
        "FLOAT", "DOUBLE", "DOUBLE PRECISION", "REAL", "BIT", "BOOL", "BOOLEAN",
        "DATE", "TIME", "DATETIME", "TIMESTAMP", "YEAR",
        "CHAR", "VARCHAR", "NCHAR", "NVARCHAR", "BINARY", "VARBINARY",
        "TINYTEXT", "TEXT", "MEDIUMTEXT", "LONGTEXT", "TINYBLOB", "BLOB", "MEDIUMBLOB", "LONGBLOB",
        "ENUM", "SET", "JSON",
        "GEOMETRY", "POINT", "LINESTRING", "POLYGON", "MULTIPOINT", "MULTILINESTRING", "MULTIPOLYGON",
        "GEOMETRYCOLLECTION", "GEOMCOLLECTION"
    });

    public MySqlColumnParts ReadColumnParts(MySqlColumnDefinition column)
    {
        string definition = column.Definition.Trim();
        int typeEnd = 0;
        foreach (string type in ColumnTypes)
        {
            if (type.Length > typeEnd && definition.StartsWith(type, StringComparison.OrdinalIgnoreCase) &&
                (definition.Length == type.Length || definition[type.Length] == '(' || char.IsWhiteSpace(definition[type.Length])))
            {
                typeEnd = type.Length;
            }
        }
        if (typeEnd == 0)
        {
            while (typeEnd < definition.Length && MySqlLexicalRules.IsIdentifierCharacter(definition[typeEnd]))
            {
                typeEnd++;
            }
        }

        string suffix = definition[typeEnd..].TrimStart();
        string size = "";
        if (suffix.StartsWith('('))
        {
            int depth = 0;
            foreach (var (position, symbol) in Punctuation(suffix, _backslashEscapes, _ansiQuotes))
            {
                if (symbol == '(')
                {
                    depth++;
                }
                else if (symbol == ')' && --depth == 0)
                {
                    size = suffix[1..position].Trim();
                    suffix = suffix[(position + 1)..].TrimStart();
                    break;
                }
            }
        }

        bool notNull = false;
        var words = TopLevelWords(suffix).ToArray();
        for (int i = 0; i < words.Length; i++)
        {
            if (!IsWord(suffix, words[i], "NULL"))
            {
                continue;
            }

            var start = words[i];
            if (i > 0 && IsWord(suffix, words[i - 1], "DEFAULT") && OnlyWhitespaceBetween(suffix, words[i - 1], start))
            {
                continue;
            }
            if (i > 0 && IsWord(suffix, words[i - 1], "NOT") && OnlyWhitespaceBetween(suffix, words[i - 1], start))
            {
                start = words[i - 1];
                notNull = true;
            }
            suffix = RemoveWords(suffix, start.Start, words[i].End);
            break;
        }

        return new MySqlColumnParts(definition[..typeEnd].ToUpperInvariant(), size, notNull, suffix);
    }

    public MySqlColumnDefinition BuildColumn(string name, MySqlColumnParts parts)
    {
        string type = parts.Type.Trim().ToUpperInvariant();
        if (!ColumnTypes.Contains(type))
        {
            throw new InvalidOperationException($"Choose a MySQL type for {name}.");
        }

        string size = parts.Size.Trim();
        if (size.Length == 0 && type is "VARCHAR" or "NVARCHAR" or "VARBINARY" or "ENUM" or "SET")
        {
            throw new InvalidOperationException($"Enter a size or value list for {name}.");
        }
        int depth = 0;
        foreach (var (_, symbol) in Punctuation(size, _backslashEscapes, _ansiQuotes))
        {
            if (symbol == '(')
            {
                depth++;
            }
            else if (symbol == ';' || symbol == ')' && --depth < 0)
            {
                throw new InvalidOperationException($"Enter valid type arguments for {name}.");
            }
        }
        if (depth != 0)
        {
            throw new InvalidOperationException($"Enter valid type arguments for {name}.");
        }

        string attributes = parts.Attributes.Trim();
        if (parts.IsNotNull)
        {
            var words = TopLevelWords(attributes).ToArray();
            for (int i = 1; i < words.Length; i++)
            {
                if (IsWord(attributes, words[i - 1], "DEFAULT") && IsWord(attributes, words[i], "NULL") &&
                    OnlyWhitespaceBetween(attributes, words[i - 1], words[i]))
                {
                    attributes = RemoveWords(attributes, words[i - 1].Start, words[i].End);
                    break;
                }
            }
        }

        string nullability = parts.IsNotNull ? " NOT NULL" : type == "TIMESTAMP" ? " NULL" : "";
        string definition = type + (size.Length == 0 ? "" : $"({size})") +
            (attributes.Length == 0 ? "" : " " + attributes) + nullability;
        ValidateDefinition(definition, $"column {name}");
        return new MySqlColumnDefinition(name, definition);
    }

    private IEnumerable<Range> TopLevelWords(string definition)
    {
        int position = 0;
        int depth = 0;
        while (position < definition.Length)
        {
            int start = position;
            char current = definition[position++];
            if (current is '\u0060' or '\'' or '"')
            {
                bool stringLiteral = current == '\'' || current == '"' && !_ansiQuotes;
                MySqlLexicalRules.SkipQuoted(definition, ref position, definition.Length, current, stringLiteral && _backslashEscapes);
            }
            else if (current == '/' && position < definition.Length && definition[position] == '*')
            {
                int end = definition.IndexOf("*/", position + 1, StringComparison.Ordinal);
                position = end < 0 ? definition.Length : end + 2;
            }
            else if (current == '(')
            {
                depth++;
            }
            else if (current == ')')
            {
                depth--;
            }
            else if (depth == 0 && MySqlLexicalRules.IsIdentifierCharacter(current))
            {
                while (position < definition.Length && MySqlLexicalRules.IsIdentifierCharacter(definition[position]))
                {
                    position++;
                }
                yield return start..position;
            }
        }
    }

    private static bool IsWord(string sql, Range word, string token) =>
        sql.AsSpan()[word].Equals(token, StringComparison.OrdinalIgnoreCase);

    private static bool OnlyWhitespaceBetween(string sql, Range first, Range second) =>
        sql.AsSpan()[first.End..second.Start].IsWhiteSpace();

    private static string RemoveWords(string sql, Index start, Index end)
    {
        string before = sql[..start].TrimEnd();
        string after = sql[end..].TrimStart();
        return before.Length == 0 ? after : after.Length == 0 ? before : $"{before} {after}";
    }
}
