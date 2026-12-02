using SQLitePCL;
using SqlWorkbay.Core;

namespace SqlWorkbay.Sqlite;

public static class SqliteStatements
{
    public static string QuoteIdentifier(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static string QualifiedName(DatabaseObject item) => $"{QuoteIdentifier(item.Schema)}.{QuoteIdentifier(item.Name)}";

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
