namespace SqlWorkbay.MySql;

public sealed record MySqlColumnParts(string Type, string Size, bool IsNotNull, string Attributes);

public sealed partial class MySqlTableDesign
{
    public static IReadOnlyList<string> ColumnTypes { get; } = Array.AsReadOnly(
    [
        "TINYINT", "SMALLINT", "MEDIUMINT", "INT", "INTEGER", "BIGINT", "DECIMAL", "NUMERIC",
        "FLOAT", "DOUBLE", "DOUBLE PRECISION", "REAL", "BIT", "BOOL", "BOOLEAN",
        "DATE", "TIME", "DATETIME", "TIMESTAMP", "YEAR",
        "CHAR", "VARCHAR", "NCHAR", "NVARCHAR", "BINARY", "VARBINARY",
        "TINYTEXT", "TEXT", "MEDIUMTEXT", "LONGTEXT", "TINYBLOB", "BLOB", "MEDIUMBLOB", "LONGBLOB",
        "ENUM", "SET", "JSON",
        "GEOMETRY", "POINT", "LINESTRING", "POLYGON", "MULTIPOINT", "MULTILINESTRING", "MULTIPOLYGON",
        "GEOMETRYCOLLECTION", "GEOMCOLLECTION"
    ]);

    public MySqlColumnParts ReadColumnParts(MySqlColumnDefinition Column)
    {
        string Definition = Column.Definition.Trim();
        int TypeEnd = 0;
        foreach (string Type in ColumnTypes)
        {
            if (Type.Length > TypeEnd && Definition.StartsWith(Type, StringComparison.OrdinalIgnoreCase) &&
                (Definition.Length == Type.Length || Definition[Type.Length] == '(' || char.IsWhiteSpace(Definition[Type.Length])))
            {
                TypeEnd = Type.Length;
            }
        }
        if (TypeEnd == 0)
        {
            while (TypeEnd < Definition.Length && MySqlLexicalRules.IsIdentifierCharacter(Definition[TypeEnd]))
            {
                TypeEnd++;
            }
        }

        string Suffix = Definition[TypeEnd..].TrimStart();
        string Size = "";
        if (Suffix.StartsWith('('))
        {
            int Depth = 0;
            foreach (var (Position, Symbol) in Punctuation(Suffix, BackslashEscapes, AnsiQuotes))
            {
                if (Symbol == '(')
                {
                    Depth++;
                }
                else if (Symbol == ')' && --Depth == 0)
                {
                    Size = Suffix[1..Position].Trim();
                    Suffix = Suffix[(Position + 1)..].TrimStart();
                    break;
                }
            }
        }

        bool NotNull = false;
        var Words = TopLevelWords(Suffix).ToArray();
        for (int I = 0; I < Words.Length; I++)
        {
            if (!IsWord(Suffix, Words[I], "NULL"))
            {
                continue;
            }

            var Start = Words[I];
            if (I > 0 && IsWord(Suffix, Words[I - 1], "DEFAULT") && OnlyWhitespaceBetween(Suffix, Words[I - 1], Start))
            {
                continue;
            }
            if (I > 0 && IsWord(Suffix, Words[I - 1], "NOT") && OnlyWhitespaceBetween(Suffix, Words[I - 1], Start))
            {
                Start = Words[I - 1];
                NotNull = true;
            }
            Suffix = RemoveWords(Suffix, Start.Start, Words[I].End);
            break;
        }

        return new MySqlColumnParts(Definition[..TypeEnd].ToUpperInvariant(), Size, NotNull, Suffix);
    }

    public MySqlColumnDefinition BuildColumn(string Name, MySqlColumnParts Parts)
    {
        string Type = Parts.Type.Trim().ToUpperInvariant();
        if (!ColumnTypes.Contains(Type))
        {
            throw new InvalidOperationException($"Choose a MySQL type for {Name}.");
        }

        string Size = Parts.Size.Trim();
        if (Size.Length == 0 && Type is "VARCHAR" or "NVARCHAR" or "VARBINARY" or "ENUM" or "SET")
        {
            throw new InvalidOperationException($"Enter a size or value list for {Name}.");
        }
        int Depth = 0;
        foreach (var (_, Symbol) in Punctuation(Size, BackslashEscapes, AnsiQuotes))
        {
            if (Symbol == '(')
            {
                Depth++;
            }
            else if (Symbol == ';' || (Symbol == ')' && --Depth < 0))
            {
                throw new InvalidOperationException($"Enter valid type arguments for {Name}.");
            }
        }
        if (Depth != 0)
        {
            throw new InvalidOperationException($"Enter valid type arguments for {Name}.");
        }

        string Attributes = Parts.Attributes.Trim();
        if (Parts.IsNotNull)
        {
            var Words = TopLevelWords(Attributes).ToArray();
            for (int I = 1; I < Words.Length; I++)
            {
                if (IsWord(Attributes, Words[I - 1], "DEFAULT") && IsWord(Attributes, Words[I], "NULL") &&
                    OnlyWhitespaceBetween(Attributes, Words[I - 1], Words[I]))
                {
                    Attributes = RemoveWords(Attributes, Words[I - 1].Start, Words[I].End);
                    break;
                }
            }
        }

        string Nullability = Parts.IsNotNull ? " NOT NULL" : Type == "TIMESTAMP" ? " NULL" : "";
        string Definition = Type + (Size.Length == 0 ? "" : $"({Size})") +
            (Attributes.Length == 0 ? "" : " " + Attributes) + Nullability;
        ValidateDefinition(Definition, $"column {Name}");
        return new MySqlColumnDefinition(Name, Definition);
    }

    private IEnumerable<Range> TopLevelWords(string Definition)
    {
        int Position = 0;
        int Depth = 0;
        while (Position < Definition.Length)
        {
            int Start = Position;
            char Current = Definition[Position++];
            if (Current is '\u0060' or '\'' or '"')
            {
                bool StringLiteral = Current == '\'' || (Current == '"' && !AnsiQuotes);
                MySqlLexicalRules.SkipQuoted(Definition, ref Position, Definition.Length, Current, StringLiteral && BackslashEscapes);
            }
            else if (Current == '/' && Position < Definition.Length && Definition[Position] == '*')
            {
                int End = Definition.IndexOf("*/", Position + 1, StringComparison.Ordinal);
                Position = End < 0 ? Definition.Length : End + 2;
            }
            else if (Current == '(')
            {
                Depth++;
            }
            else if (Current == ')')
            {
                Depth--;
            }
            else if (Depth == 0 && MySqlLexicalRules.IsIdentifierCharacter(Current))
            {
                while (Position < Definition.Length && MySqlLexicalRules.IsIdentifierCharacter(Definition[Position]))
                {
                    Position++;
                }
                yield return Start..Position;
            }
        }
    }

    private static bool IsWord(string Sql, Range Word, string Token) =>
        Sql.AsSpan()[Word].Equals(Token, StringComparison.OrdinalIgnoreCase);

    private static bool OnlyWhitespaceBetween(string Sql, Range First, Range Second) =>
        Sql.AsSpan()[First.End..Second.Start].IsWhiteSpace();

    private static string RemoveWords(string Sql, Index Start, Index End)
    {
        string Before = Sql[..Start].TrimEnd();
        string After = Sql[End..].TrimStart();
        return Before.Length == 0 ? After : After.Length == 0 ? Before : $"{Before} {After}";
    }
}
