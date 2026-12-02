using SqlWorkbay.Core;

namespace SqlWorkbay.Mdb;

public static class MdbEditorLanguage
{
    public static IReadOnlyList<string> Keywords { get; } = Array.AsReadOnly(new[]
    {
        "AND", "AS", "ASC", "BY", "DESC", "FALSE", "FROM", "IS", "LIKE", "NOT", "NULL", "ORDER", "SELECT", "TOP", "TRUE", "WHERE"
    });

    public static IReadOnlyList<string> Functions { get; } = Array.Empty<string>();

    private static readonly HashSet<string> KeywordNames = new(Keywords, StringComparer.OrdinalIgnoreCase);

    public static SqlTextSpan? FindCurrentStatement(string sql, int caret, CancellationToken token) =>
        SqlStatementLocator.FindLexical(sql, caret, Tokenize(sql, token), token);

    public static SqlToken[] Tokenize(string sql, CancellationToken token = default)
    {
        var tokens = new List<SqlToken>();
        var keywords = KeywordNames.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int end = 0; end < sql.Length;)
        {
            token.ThrowIfCancellationRequested();
            int start = end++;
            char character = sql[start];
            if (char.IsWhiteSpace(character))
            {
                continue;
            }

            var kind = SqlTokenKind.Symbol;
            bool complete = true;
            if (character == '-' && end < sql.Length && sql[end] == '-')
            {
                int newline = sql.AsSpan(end + 1).IndexOfAny('\r', '\n');
                end = newline < 0 ? sql.Length : end + 1 + newline;
                kind = SqlTokenKind.Comment;
            }
            else if (character == '/' && end < sql.Length && sql[end] == '*')
            {
                int close = sql.IndexOf("*/", end + 1, StringComparison.Ordinal);
                complete = close >= 0;
                end = complete ? close + 2 : sql.Length;
                kind = SqlTokenKind.Comment;
            }
            else if (character is '[' or '\'' or '"' or '#')
            {
                char delimiter = character == '[' ? ']' : character;
                complete = ReadDelimited(sql, ref end, delimiter);
                kind = character == '[' ? SqlTokenKind.QuotedIdentifier : SqlTokenKind.String;
            }
            else if (char.IsLetter(character) || character == '_')
            {
                while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_'))
                {
                    end++;
                }
                kind = keywords.Contains(sql.AsSpan(start, end - start)) ? SqlTokenKind.Keyword : SqlTokenKind.Identifier;
            }
            else if (char.IsAsciiDigit(character) || character == '.' && end < sql.Length && char.IsAsciiDigit(sql[end]))
            {
                end = ReadNumber(sql, start);
                kind = SqlTokenKind.Number;
            }
            tokens.Add(new SqlToken(start, end - start, kind, complete));
        }
        return tokens.ToArray();
    }

    private static bool ReadDelimited(string sql, ref int end, char delimiter)
    {
        while (end < sql.Length)
        {
            if (sql[end++] != delimiter)
            {
                continue;
            }
            if (delimiter == '#' || end == sql.Length || sql[end] != delimiter)
            {
                return true;
            }
            end++;
        }
        return false;
    }

    private static int ReadNumber(string sql, int index)
    {
        index = ReadDigits(sql, index);
        if (index < sql.Length && sql[index] == '.')
        {
            index = ReadDigits(sql, index + 1);
        }
        if (index < sql.Length && sql[index] is 'e' or 'E')
        {
            int exponent = index + 1;
            if (exponent < sql.Length && sql[exponent] is '+' or '-')
            {
                exponent++;
            }
            int end = ReadDigits(sql, exponent);
            if (end > exponent)
            {
                return end;
            }
        }
        return index;
    }

    private static int ReadDigits(string sql, int index)
    {
        while (index < sql.Length && char.IsAsciiDigit(sql[index]))
        {
            index++;
        }
        return index;
    }
}
