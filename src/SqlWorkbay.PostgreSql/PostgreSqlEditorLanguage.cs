using SqlWorkbay.Core;

namespace SqlWorkbay.PostgreSql;

public static class PostgreSqlEditorLanguage
{
    public static IReadOnlyList<string> Keywords { get; } = Array.AsReadOnly(
        ("ALTER AND AS ASC BEGIN BETWEEN BY CALL CASE CHECK COMMIT CONSTRAINT CREATE CROSS DEFAULT DELETE DESC DISTINCT " +
            "DROP ELSE END EXISTS EXPLAIN FALSE FETCH FOR FOREIGN FROM FULL GRANT GROUP HAVING IN INNER INSERT INTERSECT " +
            "INTO IS JOIN LATERAL LEFT LIKE LIMIT NATURAL NOT NULL NULLS OFFSET ON OR ORDER OUTER OVER PRIMARY REFERENCES " +
            "RECURSIVE RENAME RETURNING REVOKE RIGHT ROLLBACK SELECT SET TABLE THEN TRUE UNION UNIQUE UPDATE USING " +
            "VALUES VIEW WHEN WHERE WINDOW WITH").Split(' '));

    public static IReadOnlyList<string> Functions { get; } = Array.AsReadOnly(
        ("ABS ARRAY_AGG AVG CAST COALESCE CONCAT COUNT CURRENT_DATABASE CURRENT_SCHEMA DATE_TRUNC EXTRACT " +
            "GREATEST JSON_AGG JSONB_AGG LEAST LENGTH LOWER MAX MIN NOW NULLIF ROUND ROW_NUMBER STRING_AGG SUM TRIM UPPER")
            .Split(' '));

    private static readonly HashSet<string> KeywordNames = new(Keywords, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> FunctionNames = new(Functions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> SchemaChanges = new(["CREATE", "ALTER", "DROP", "RENAME"], StringComparer.OrdinalIgnoreCase);

    public static string QuoteIdentifier(string Value) => "\"" + Value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static string QualifiedName(DatabaseObject Item) => $"{QuoteIdentifier(Item.Schema)}.{QuoteIdentifier(Item.Name)}";

    public static string Preview(DatabaseObject Item) => $"SELECT * FROM {QualifiedName(Item)} LIMIT 100;";

    public static bool MayChangeSchema(string Sql) => Tokenize(Sql).Any(Token =>
        Token.Kind == SqlTokenKind.Keyword && SchemaChanges.GetAlternateLookup<ReadOnlySpan<char>>()
            .Contains(Sql.AsSpan(Token.Start, Token.Length)));

    public static bool RequiresConfirmation(string Sql) =>
        PostgreSqlStatementGuard.RequiresConfirmation(Sql, Tokenize(Sql)) ||
        (Sql.Contains('\\') && PostgreSqlStatementGuard.RequiresConfirmation(Sql, Tokenize(Sql, OrdinaryBackslashEscapes: true, default)));

    internal static string? BoundedPreviewSql(string Sql, int Limit)
    {
        int? Position = SqlSelectPreview.FindLimitPosition(Sql, Tokenize(Sql));
        if (Position is null || (Sql.Contains('\\') &&
            SqlSelectPreview.FindLimitPosition(Sql, Tokenize(Sql, OrdinaryBackslashEscapes: true, default)) != Position))
        {
            return null;
        }
        return Sql.Insert(Position.Value, FormattableString.Invariant($" LIMIT {Limit}"));
    }

    public static SqlTextSpan? FindCurrentStatement(string Sql, int Caret, CancellationToken Token)
    {
        var Standard = Locate(OrdinaryBackslashEscapes: false);
        // Tabs may change standard_conforming_strings. Keep a statement only if its range is identical in either mode.
        return Standard is null || !Sql.Contains('\\') || Standard == Locate(OrdinaryBackslashEscapes: true)
            ? Standard : null;

        SqlTextSpan? Locate(bool OrdinaryBackslashEscapes) =>
            SqlStatementLocator.FindLexical(Sql, Caret, Tokenize(Sql, OrdinaryBackslashEscapes, Token), Token,
                Statement => Ambiguous(Sql, Statement));
    }

    internal static SqlDiagnostic? FindSyntaxError(string Sql, CancellationToken Token)
    {
        var Range = Check(OrdinaryBackslashEscapes: false);
        return Range is null || !Sql.Contains('\\') || Range == Check(OrdinaryBackslashEscapes: true) ? Range : null;

        SqlDiagnostic? Check(bool OrdinaryBackslashEscapes) => SqlSyntaxChecks.FindError(Sql,
            Tokenize(Sql, OrdinaryBackslashEscapes, Token), Token, AllowEmptySelectList: true);
    }

    private static bool Ambiguous(string Sql, ReadOnlySpan<SqlToken> Statement)
    {
        bool FirstCode = true;
        bool Begin = false;
        bool Copy = false;
        bool From = false;
        foreach (var Lexeme in Statement)
        {
            if (Lexeme.Kind == SqlTokenKind.Comment)
            {
                continue;
            }
            if (FirstCode)
            {
                if (Sql.AsSpan(Lexeme.Start, Lexeme.Length).SequenceEqual("\\"))
                {
                    return true;
                }
                Copy = SqlStatementLocator.IsWord(Sql, Lexeme, "COPY");
                FirstCode = false;
            }
            // SQL-standard routine bodies have their own statement terminators, and COPY can be followed by raw data.
            if ((Begin && SqlStatementLocator.IsWord(Sql, Lexeme, "ATOMIC")) ||
                (Copy && From && SqlStatementLocator.IsWord(Sql, Lexeme, "STDIN")))
            {
                return true;
            }
            Begin = SqlStatementLocator.IsWord(Sql, Lexeme, "BEGIN");
            From = SqlStatementLocator.IsWord(Sql, Lexeme, "FROM");
        }
        return false;
    }

    public static SqlToken[] Tokenize(string Sql, CancellationToken Token = default) =>
        Tokenize(Sql, OrdinaryBackslashEscapes: false, Token);

    private static SqlToken[] Tokenize(string Sql, bool OrdinaryBackslashEscapes, CancellationToken Token)
    {
        var Tokens = new List<SqlToken>();
        var Keywords = KeywordNames.GetAlternateLookup<ReadOnlySpan<char>>();
        var Functions = FunctionNames.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int End = 0; End < Sql.Length;)
        {
            Token.ThrowIfCancellationRequested();
            int Start = End++;
            char Character = Sql[Start];
            char Next = End < Sql.Length ? Sql[End] : '\0';
            if (char.IsWhiteSpace(Character))
            {
                continue;
            }

            var Kind = SqlTokenKind.Symbol;
            bool Complete = true;
            if (Character == '-' && Next == '-')
            {
                int LineEnd = Sql.AsSpan(End + 1).IndexOfAny('\r', '\n');
                End = LineEnd < 0 ? Sql.Length : End + 1 + LineEnd;
                Complete = false;
                Kind = SqlTokenKind.Comment;
            }
            else if (Character == '/' && Next == '*')
            {
                End++;
                Complete = ReadBlockComment(Sql, ref End, Token);
                Kind = SqlTokenKind.Comment;
            }
            else if (Character is '\'' or '"' || ((Character is 'E' or 'e') && Next == '\''))
            {
                bool Escapes = Character is 'E' or 'e';
                char Delimiter = Escapes ? Sql[End++] : Character;
                Complete = ReadDelimited(Sql, ref End, Delimiter, Escapes || (Delimiter == '\'' && OrdinaryBackslashEscapes));
                Kind = Delimiter == '"' ? SqlTokenKind.QuotedIdentifier : SqlTokenKind.String;
            }
            else if (Character == '$' && ReadDollarDelimiter(Sql, End) is int DelimiterEnd)
            {
                var Delimiter = Sql.AsSpan(Start, DelimiterEnd - Start);
                int Closing = Sql.AsSpan(DelimiterEnd).IndexOf(Delimiter, StringComparison.Ordinal);
                Complete = Closing >= 0;
                End = Complete ? DelimiterEnd + Closing + Delimiter.Length : Sql.Length;
                Kind = SqlTokenKind.String;
            }
            else if (Character == '$' && char.IsAsciiDigit(Next))
            {
                while (End < Sql.Length && char.IsAsciiDigit(Sql[End]))
                {
                    End++;
                }
                Kind = SqlTokenKind.Variable;
            }
            else if (IsIdentifierStart(Character))
            {
                while (End < Sql.Length && (IsIdentifierStart(Sql[End]) || char.IsAsciiDigit(Sql[End]) || Sql[End] == '$'))
                {
                    End++;
                }
                var Word = Sql.AsSpan(Start, End - Start);
                var Following = Sql.AsSpan(End).TrimStart();
                Kind = Functions.Contains(Word) && !Following.IsEmpty && Following[0] == '(' ? SqlTokenKind.Function :
                    Keywords.Contains(Word) ? SqlTokenKind.Keyword : SqlTokenKind.Identifier;
            }
            else if (char.IsAsciiDigit(Character) || (Character == '.' && char.IsAsciiDigit(Next)))
            {
                End = ReadNumber(Sql, Start);
                Kind = SqlTokenKind.Number;
            }
            Tokens.Add(new SqlToken(Start, End - Start, Kind, Complete));
        }
        return Tokens.ToArray();
    }

    private static bool IsIdentifierStart(char Value) => char.IsAsciiLetter(Value) || Value == '_' || Value >= '\u0080';

    private static int? ReadDollarDelimiter(string Sql, int End)
    {
        if (End < Sql.Length && IsIdentifierStart(Sql[End]))
        {
            End++;
            while (End < Sql.Length && (IsIdentifierStart(Sql[End]) || char.IsAsciiDigit(Sql[End])))
            {
                End++;
            }
        }
        return End < Sql.Length && Sql[End] == '$' ? End + 1 : null;
    }

    private static bool ReadDelimited(string Sql, ref int End, char Delimiter, bool Escapes)
    {
        while (End < Sql.Length)
        {
            char Value = Sql[End++];
            if (Escapes && Value == '\\' && End < Sql.Length)
            {
                End++;
            }
            else if (Value == Delimiter)
            {
                if (End == Sql.Length || Sql[End] != Delimiter)
                {
                    return true;
                }
                End++;
            }
        }
        return false;
    }

    private static bool ReadBlockComment(string Sql, ref int End, CancellationToken Token)
    {
        int Depth = 1;
        while (End + 1 < Sql.Length)
        {
            Token.ThrowIfCancellationRequested();
            if (Sql[End] == '/' && Sql[End + 1] == '*')
            {
                Depth++;
                End += 2;
            }
            else if (Sql[End] == '*' && Sql[End + 1] == '/')
            {
                End += 2;
                if (--Depth == 0)
                {
                    return true;
                }
            }
            else
            {
                End++;
            }
        }
        End = Sql.Length;
        return false;
    }

    private static int ReadNumber(string Sql, int Start)
    {
        int End = ReadDigits(Sql, Start);
        if (End < Sql.Length && Sql[End] == '.')
        {
            End = ReadDigits(Sql, End + 1);
        }
        if (End < Sql.Length && (Sql[End] is 'e' or 'E'))
        {
            int Exponent = End + 1;
            if (Exponent < Sql.Length && (Sql[Exponent] is '+' or '-'))
            {
                Exponent++;
            }
            int DigitsEnd = ReadDigits(Sql, Exponent);
            if (DigitsEnd > Exponent)
            {
                End = DigitsEnd;
            }
        }
        return End;
    }

    private static int ReadDigits(string Sql, int Index)
    {
        while (Index < Sql.Length && (char.IsAsciiDigit(Sql[Index]) || Sql[Index] == '_'))
        {
            Index++;
        }
        return Index;
    }
}
