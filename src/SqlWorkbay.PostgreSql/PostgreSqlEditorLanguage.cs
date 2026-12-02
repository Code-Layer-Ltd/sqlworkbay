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

    public static string QuoteIdentifier(string value) => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static string QualifiedName(DatabaseObject item) => $"{QuoteIdentifier(item.Schema)}.{QuoteIdentifier(item.Name)}";

    public static string Preview(DatabaseObject item) => $"SELECT * FROM {QualifiedName(item)} LIMIT 100;";

    public static bool MayChangeSchema(string sql) => Tokenize(sql).Any(token =>
        token.Kind == SqlTokenKind.Keyword && SchemaChanges.GetAlternateLookup<ReadOnlySpan<char>>()
            .Contains(sql.AsSpan(token.Start, token.Length)));

    public static bool RequiresConfirmation(string sql) =>
        SqlStatementGuard.RequiresConfirmation(sql, Tokenize(sql)) ||
        sql.Contains('\\') && SqlStatementGuard.RequiresConfirmation(sql, Tokenize(sql, ordinaryBackslashEscapes: true, default));

    public static SqlTextSpan? FindCurrentStatement(string sql, int caret, CancellationToken token)
    {
        var standard = Locate(ordinaryBackslashEscapes: false);
        // Tabs may change standard_conforming_strings. Keep a statement only if its range is identical in either mode.
        return standard is null || !sql.Contains('\\') || standard == Locate(ordinaryBackslashEscapes: true)
            ? standard : null;

        SqlTextSpan? Locate(bool ordinaryBackslashEscapes) =>
            SqlStatementLocator.FindLexical(sql, caret, Tokenize(sql, ordinaryBackslashEscapes, token), token,
                statement => Ambiguous(sql, statement));
    }

    private static bool Ambiguous(string sql, ReadOnlySpan<SqlToken> statement)
    {
        bool firstCode = true;
        bool begin = false;
        bool copy = false;
        bool from = false;
        foreach (var lexeme in statement)
        {
            if (lexeme.Kind == SqlTokenKind.Comment)
            {
                continue;
            }
            if (firstCode)
            {
                if (sql.AsSpan(lexeme.Start, lexeme.Length).SequenceEqual("\\"))
                {
                    return true;
                }
                copy = SqlStatementLocator.IsWord(sql, lexeme, "COPY");
                firstCode = false;
            }
            // SQL-standard routine bodies have their own statement terminators, and COPY can be followed by raw data.
            if (begin && SqlStatementLocator.IsWord(sql, lexeme, "ATOMIC") ||
                copy && from && SqlStatementLocator.IsWord(sql, lexeme, "STDIN"))
            {
                return true;
            }
            begin = SqlStatementLocator.IsWord(sql, lexeme, "BEGIN");
            from = SqlStatementLocator.IsWord(sql, lexeme, "FROM");
        }
        return false;
    }

    public static SqlToken[] Tokenize(string sql, CancellationToken token = default) =>
        Tokenize(sql, ordinaryBackslashEscapes: false, token);

    private static SqlToken[] Tokenize(string sql, bool ordinaryBackslashEscapes, CancellationToken token)
    {
        var tokens = new List<SqlToken>();
        var keywords = KeywordNames.GetAlternateLookup<ReadOnlySpan<char>>();
        var functions = FunctionNames.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int end = 0; end < sql.Length;)
        {
            token.ThrowIfCancellationRequested();
            int start = end++;
            char character = sql[start];
            char next = end < sql.Length ? sql[end] : '\0';
            if (char.IsWhiteSpace(character))
            {
                continue;
            }

            var kind = SqlTokenKind.Symbol;
            bool complete = true;
            if (character == '-' && next == '-')
            {
                int lineEnd = sql.AsSpan(end + 1).IndexOfAny('\r', '\n');
                end = lineEnd < 0 ? sql.Length : end + 1 + lineEnd;
                complete = false;
                kind = SqlTokenKind.Comment;
            }
            else if (character == '/' && next == '*')
            {
                end++;
                complete = ReadBlockComment(sql, ref end, token);
                kind = SqlTokenKind.Comment;
            }
            else if (character is '\'' or '"' || (character is 'E' or 'e') && next == '\'')
            {
                bool escapes = character is 'E' or 'e';
                char delimiter = escapes ? sql[end++] : character;
                complete = ReadDelimited(sql, ref end, delimiter, escapes || delimiter == '\'' && ordinaryBackslashEscapes);
                kind = delimiter == '"' ? SqlTokenKind.QuotedIdentifier : SqlTokenKind.String;
            }
            else if (character == '$' && ReadDollarDelimiter(sql, end) is int delimiterEnd)
            {
                var delimiter = sql.AsSpan(start, delimiterEnd - start);
                int closing = sql.AsSpan(delimiterEnd).IndexOf(delimiter, StringComparison.Ordinal);
                complete = closing >= 0;
                end = complete ? delimiterEnd + closing + delimiter.Length : sql.Length;
                kind = SqlTokenKind.String;
            }
            else if (character == '$' && char.IsAsciiDigit(next))
            {
                while (end < sql.Length && char.IsAsciiDigit(sql[end]))
                {
                    end++;
                }
                kind = SqlTokenKind.Variable;
            }
            else if (IsIdentifierStart(character))
            {
                while (end < sql.Length && (IsIdentifierStart(sql[end]) || char.IsAsciiDigit(sql[end]) || sql[end] == '$'))
                {
                    end++;
                }
                var word = sql.AsSpan(start, end - start);
                var following = sql.AsSpan(end).TrimStart();
                kind = functions.Contains(word) && !following.IsEmpty && following[0] == '(' ? SqlTokenKind.Function :
                    keywords.Contains(word) ? SqlTokenKind.Keyword : SqlTokenKind.Identifier;
            }
            else if (char.IsAsciiDigit(character) || character == '.' && char.IsAsciiDigit(next))
            {
                end = ReadNumber(sql, start);
                kind = SqlTokenKind.Number;
            }
            tokens.Add(new SqlToken(start, end - start, kind, complete));
        }
        return tokens.ToArray();
    }

    private static bool IsIdentifierStart(char value) => char.IsAsciiLetter(value) || value == '_' || value >= '\u0080';

    private static int? ReadDollarDelimiter(string sql, int end)
    {
        if (end < sql.Length && IsIdentifierStart(sql[end]))
        {
            end++;
            while (end < sql.Length && (IsIdentifierStart(sql[end]) || char.IsAsciiDigit(sql[end])))
            {
                end++;
            }
        }
        return end < sql.Length && sql[end] == '$' ? end + 1 : null;
    }

    private static bool ReadDelimited(string sql, ref int end, char delimiter, bool escapes)
    {
        while (end < sql.Length)
        {
            char value = sql[end++];
            if (escapes && value == '\\' && end < sql.Length)
            {
                end++;
            }
            else if (value == delimiter)
            {
                if (end == sql.Length || sql[end] != delimiter)
                {
                    return true;
                }
                end++;
            }
        }
        return false;
    }

    private static bool ReadBlockComment(string sql, ref int end, CancellationToken token)
    {
        int depth = 1;
        while (end + 1 < sql.Length)
        {
            token.ThrowIfCancellationRequested();
            if (sql[end] == '/' && sql[end + 1] == '*')
            {
                depth++;
                end += 2;
            }
            else if (sql[end] == '*' && sql[end + 1] == '/')
            {
                end += 2;
                if (--depth == 0)
                {
                    return true;
                }
            }
            else
            {
                end++;
            }
        }
        end = sql.Length;
        return false;
    }

    private static int ReadNumber(string sql, int start)
    {
        int end = ReadDigits(sql, start);
        if (end < sql.Length && sql[end] == '.')
        {
            end = ReadDigits(sql, end + 1);
        }
        if (end < sql.Length && (sql[end] is 'e' or 'E'))
        {
            int exponent = end + 1;
            if (exponent < sql.Length && (sql[exponent] is '+' or '-'))
            {
                exponent++;
            }
            int digitsEnd = ReadDigits(sql, exponent);
            if (digitsEnd > exponent)
            {
                end = digitsEnd;
            }
        }
        return end;
    }

    private static int ReadDigits(string sql, int index)
    {
        while (index < sql.Length && (char.IsAsciiDigit(sql[index]) || sql[index] == '_'))
        {
            index++;
        }
        return index;
    }
}
