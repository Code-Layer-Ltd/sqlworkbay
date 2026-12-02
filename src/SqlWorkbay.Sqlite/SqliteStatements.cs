using SQLitePCL;
using SqlWorkbay.Core;

namespace SqlWorkbay.Sqlite;

public static class SqliteStatements
{
    public static string QuoteIdentifier(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static string QualifiedName(DatabaseObject item) => $"{QuoteIdentifier(item.Schema)}.{QuoteIdentifier(item.Name)}";

    public static bool RequiresConfirmation(string sql) => SplitStatements(sql, CancellationToken.None).Any(statement =>
        SqlStatementGuard.RequiresConfirmation(statement, Tokenize(statement), singleStatement: true));

    public static SqlToken[] TokenizeForFormatting(string sql, CancellationToken token) => Tokenize(sql, token).ToArray();

    private static IEnumerable<SqlToken> Tokenize(string sql, CancellationToken token = default)
    {
        for (int end = 0; end < sql.Length;)
        {
            token.ThrowIfCancellationRequested();
            int start = end++;
            char character = sql[start];
            char next = end < sql.Length ? sql[end] : '\0';
            var kind = SqlTokenKind.Symbol;
            bool complete = true;
            if (char.IsWhiteSpace(character) || character == '\uFEFF')
            {
                continue;
            }
            if (character == '-' && next == '-')
            {
                int lineEnd = sql.IndexOf('\n', end + 1);
                end = lineEnd < 0 ? sql.Length : lineEnd;
                kind = SqlTokenKind.Comment;
            }
            else if (character == '/' && next == '*')
            {
                int close = sql.IndexOf("*/", end + 1, StringComparison.Ordinal);
                complete = close >= 0;
                end = close < 0 ? sql.Length : close + 2;
                kind = SqlTokenKind.Comment;
            }
            else if (character is '\'' or '"' or '[' or '`')
            {
                char delimiter = character == '[' ? ']' : character;
                complete = false;
                while (end < sql.Length)
                {
                    if (sql[end++] == delimiter)
                    {
                        if (delimiter == ']' || end == sql.Length || sql[end] != delimiter)
                        {
                            complete = true;
                            break;
                        }
                        end++;
                    }
                }
                kind = character == '\'' ? SqlTokenKind.String : SqlTokenKind.QuotedIdentifier;
            }
            else if (character is '@' or ':' or '$' or '?')
            {
                kind = SqlTokenKind.Variable;
                if (character == '?')
                {
                    while (end < sql.Length && char.IsAsciiDigit(sql[end]))
                    {
                        end++;
                    }
                }
                else
                {
                    while (end < sql.Length)
                    {
                        if (IsIdentifierCharacter(sql[end]))
                        {
                            end++;
                        }
                        else if (end + 1 < sql.Length && sql[end] == ':' && sql[end + 1] == ':')
                        {
                            end += 2;
                        }
                        else
                        {
                            break;
                        }
                    }
                    if (end > start + 1 && end < sql.Length && sql[end] == '(')
                    {
                        while (++end < sql.Length && sql[end] != ')' && !char.IsWhiteSpace(sql[end]))
                        {
                        }
                        complete = end < sql.Length && sql[end] == ')';
                        if (complete)
                        {
                            end++;
                        }
                    }
                }
            }
            else if (IsIdentifierCharacter(character))
            {
                while (end < sql.Length && IsIdentifierCharacter(sql[end]))
                {
                    end++;
                }
                kind = SqlTokenKind.Identifier;
            }
            yield return new SqlToken(start, end - start, kind, complete);
        }
    }

    private static bool IsIdentifierCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '_' or '$' || character >= '\u0080';

    public static SqlTextSpan? FindCurrentStatement(string sql, int caret, CancellationToken token)
    {
        SqlTextSpan? match = null;
        foreach (var (span, terminated) in SplitStatementSpans(sql, token))
        {
            int firstCode = FirstCode(sql, span);
            if (firstCode > caret)
            {
                return match;
            }
            if (firstCode >= span.End || caret > span.End)
            {
                continue;
            }

            var statement = sql.AsSpan(span.Start, span.Length).Trim();
            if (!terminated && raw.sqlite3_complete(string.Concat(statement, "\n;")) == 0)
            {
                return null;
            }

            int start = span.Start;
            int end = span.End;
            while (char.IsWhiteSpace(sql[start]))
            {
                start++;
            }
            while (char.IsWhiteSpace(sql[end - 1]))
            {
                end--;
            }
            if (caret <= end)
            {
                match = new SqlTextSpan(start, end - start);
            }
        }
        return match;
    }

    internal static IEnumerable<string> SplitStatements(string sql, CancellationToken token) =>
        SplitStatementSpans(sql, token).Select(item => sql[item.Span.Start..item.Span.End]);

    private static IEnumerable<(SqlTextSpan Span, bool Terminated)> SplitStatementSpans(string sql, CancellationToken token)
    {
        if (sql.Contains('\0'))
        {
            throw new InvalidOperationException("SQLite SQL cannot contain a null character.");
        }

        // Microsoft.Data.Sqlite executes pending statements when disposing a reader.
        // Submit individual statements so cancellation can stop before the rest of the batch.
        int start = 0;
        for (int end = sql.IndexOf(';'); end >= 0; end = sql.IndexOf(';', end + 1))
        {
            token.ThrowIfCancellationRequested();
            string candidate = sql[start..(end + 1)];
            if (raw.sqlite3_complete(candidate) != 0)
            {
                yield return (new SqlTextSpan(start, end + 1 - start), true);
                start = end + 1;
            }
        }

        if (!sql.AsSpan(start).IsWhiteSpace())
        {
            yield return (new SqlTextSpan(start, sql.Length - start), false);
        }
    }

    private static int FirstCode(string sql, SqlTextSpan span)
    {
        int index = span.Start;
        while (index < span.End)
        {
            if (char.IsWhiteSpace(sql[index]) || sql[index] == ';')
            {
                index++;
                continue;
            }
            var rest = sql.AsSpan(index, span.End - index);
            if (rest.StartsWith("--", StringComparison.Ordinal))
            {
                int next = rest.IndexOfAny('\r', '\n');
                index = next < 0 ? span.End : index + next;
            }
            else if (rest.StartsWith("/*", StringComparison.Ordinal))
            {
                int next = rest[2..].IndexOf("*/", StringComparison.Ordinal);
                index = next < 0 ? span.End : index + next + 4;
            }
            else
            {
                break;
            }
        }
        return index;
    }
}
