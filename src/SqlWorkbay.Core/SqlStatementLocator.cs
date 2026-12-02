namespace SqlWorkbay.Core;

public readonly record struct SqlTextSpan(int Start, int Length)
{
    public int End => Start + Length;
}

public static class SqlStatementLocator
{
    public static SqlTextSpan? FindLexical(string sql, int caret, SqlToken[] tokens, CancellationToken token,
        Func<ReadOnlySpan<SqlToken>, bool>? ambiguousStatement = null)
    {
        int start = -1;
        int firstCode = -1;
        int end = 0;
        int depth = 0;
        bool incomplete = false;
        SqlTextSpan? match = null;
        for (int index = 0; index < tokens.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var lexeme = tokens[index];
            if (lexeme.Kind == SqlTokenKind.Comment)
            {
                if (start < 0)
                {
                    start = index;
                }
                if (!lexeme.Complete && sql.AsSpan(lexeme.Start, lexeme.Length).StartsWith("/*", StringComparison.Ordinal))
                {
                    incomplete = true;
                }
                continue;
            }

            var text = sql.AsSpan(lexeme.Start, lexeme.Length);
            if (lexeme.Kind == SqlTokenKind.Symbol && depth == 0 && text.SequenceEqual(";"))
            {
                if (Ambiguous(index))
                {
                    return null;
                }
                if (ContainsCaret(lexeme.End))
                {
                    match = new SqlTextSpan(tokens[start].Start, lexeme.End - tokens[start].Start);
                }
                start = firstCode = -1;
                incomplete = false;
                continue;
            }

            if (firstCode < 0)
            {
                if (lexeme.Start > caret)
                {
                    return match;
                }
                firstCode = index;
                if (start < 0)
                {
                    start = index;
                }
            }
            if (lexeme.Kind == SqlTokenKind.Symbol)
            {
                if (text.SequenceEqual("("))
                {
                    depth++;
                }
                else if (text.SequenceEqual(")"))
                {
                    if (depth == 0)
                    {
                        incomplete = true;
                    }
                    else
                    {
                        depth--;
                    }
                }
            }
            incomplete |= !lexeme.Complete;
            end = lexeme.End;
        }

        if (Ambiguous(tokens.Length))
        {
            return null;
        }
        return depth == 0 && ContainsCaret(end) ? new SqlTextSpan(tokens[start].Start, end - tokens[start].Start) : match;

        bool ContainsCaret(int statementEnd) => firstCode >= 0 && caret >= tokens[firstCode].Start && caret <= statementEnd && !incomplete;
        bool Ambiguous(int last) => start >= 0 && ambiguousStatement?.Invoke(tokens.AsSpan(start, last - start)) == true;
    }

    public static bool IsWord(string sql, SqlToken lexeme, string word) =>
        lexeme.Kind is SqlTokenKind.Keyword or SqlTokenKind.Identifier or SqlTokenKind.Function &&
        sql.AsSpan(lexeme.Start, lexeme.Length).Equals(word, StringComparison.OrdinalIgnoreCase);
}
