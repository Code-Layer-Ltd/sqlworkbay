namespace SqlWorkbay.Core;

public static class SqlStatementGuard
{
    public static bool RequiresConfirmation(string sql, IEnumerable<SqlToken> tokens, bool singleStatement = false)
    {
        var code = tokens.Where(token => token.Kind != SqlTokenKind.Comment).ToArray();
        if (singleStatement)
        {
            return CheckStatement(sql, code);
        }

        int depth = 0;
        int start = 0;
        for (int index = 0; index < code.Length; index++)
        {
            switch (Symbol(sql, code[index]))
            {
                case '(':
                    depth++;
                    break;
                case ')':
                    depth = Math.Max(0, depth - 1);
                    break;
                case ';' when depth == 0:
                    if (CheckStatement(sql, code.AsSpan(start, index - start)))
                    {
                        return true;
                    }
                    start = index + 1;
                    break;
            }
        }
        return CheckStatement(sql, code.AsSpan(start));
    }

    private static bool CheckStatement(string sql, ReadOnlySpan<SqlToken> tokens)
    {
        if (IsWord(sql, tokens, 0, "EXPLAIN"))
        {
            tokens = ExplainedCommand(sql, tokens);
        }
        if (!IsWord(sql, tokens, 0, "WITH"))
        {
            return CheckCommand(sql, tokens);
        }

        // PostgreSQL can execute data changes inside a CTE as well as in its main statement.
        var pending = new Stack<(int Start, int End)>();
        pending.Push((0, tokens.Length));
        while (pending.TryPop(out var range))
        {
            var statement = tokens[range.Start..range.End];
            if (!IsWord(sql, statement, 0, "WITH"))
            {
                if (CheckCommand(sql, statement))
                {
                    return true;
                }
                continue;
            }

            int index = IsWord(sql, statement, 1, "RECURSIVE") ? 2 : 1;
            while (index < statement.Length)
            {
                index++; // CTE name
                if (SymbolAt(sql, statement, index) == '(')
                {
                    index = AfterParentheses(sql, statement, index);
                }
                if (!IsWord(sql, statement, index, "AS"))
                {
                    break;
                }
                index++;
                if (IsWord(sql, statement, index, "NOT"))
                {
                    index++;
                }
                if (IsWord(sql, statement, index, "MATERIALIZED"))
                {
                    index++;
                }
                if (SymbolAt(sql, statement, index) != '(')
                {
                    break;
                }

                int body = index + 1;
                index = AfterParentheses(sql, statement, index);
                int bodyEnd = SymbolAt(sql, statement, index - 1) == ')' ? index - 1 : index;
                pending.Push((range.Start + body, range.Start + bodyEnd));
                if (IsWord(sql, statement, index, "SEARCH"))
                {
                    index = AfterClauseName(sql, statement, index, "SET");
                }
                if (IsWord(sql, statement, index, "CYCLE"))
                {
                    index = AfterClauseName(sql, statement, index, "USING");
                }
                if (SymbolAt(sql, statement, index) != ',')
                {
                    pending.Push((range.Start + index, range.End));
                    break;
                }
                index++;
            }
        }
        return false;
    }

    private static ReadOnlySpan<SqlToken> ExplainedCommand(string sql, ReadOnlySpan<SqlToken> tokens)
    {
        if (IsAnalyze(sql, tokens, 1))
        {
            return tokens[(IsWord(sql, tokens, 2, "VERBOSE") ? 3 : 2)..];
        }
        if (SymbolAt(sql, tokens, 1) == '(')
        {
            int command = AfterParentheses(sql, tokens, 1);
            for (int index = 2; index < command - 1; index++)
            {
                if (IsAnalyze(sql, tokens, index) && (index == 2 || SymbolAt(sql, tokens, index - 1) == ','))
                {
                    var value = sql.AsSpan(tokens[index + 1].Start, tokens[index + 1].Length).Trim('\'').Trim('"');
                    if (!value.Equals("FALSE", StringComparison.OrdinalIgnoreCase) &&
                        !value.Equals("OFF", StringComparison.OrdinalIgnoreCase) &&
                        !value.Equals("NO", StringComparison.OrdinalIgnoreCase) && !value.SequenceEqual("0"))
                    {
                        return tokens[command..];
                    }
                }
            }
        }
        return [];
    }

    private static bool IsAnalyze(string sql, ReadOnlySpan<SqlToken> tokens, int index) =>
        IsWord(sql, tokens, index, "ANALYZE") || IsWord(sql, tokens, index, "ANALYSE");

    private static bool CheckCommand(string sql, ReadOnlySpan<SqlToken> tokens)
    {
        if (IsWord(sql, tokens, 0, "DROP") || IsWord(sql, tokens, 0, "TRUNCATE"))
        {
            return true;
        }
        if (!IsWord(sql, tokens, 0, "UPDATE") && !IsWord(sql, tokens, 0, "DELETE"))
        {
            return false;
        }

        for (int index = 1; index < tokens.Length;)
        {
            if (IsWord(sql, tokens, index, "WHERE"))
            {
                return false;
            }
            index = Symbol(sql, tokens[index]) == '(' ? AfterParentheses(sql, tokens, index) : index + 1;
        }
        return true;
    }

    private static int AfterParentheses(string sql, ReadOnlySpan<SqlToken> tokens, int opening)
    {
        int depth = 1;
        for (int index = opening + 1; index < tokens.Length; index++)
        {
            switch (Symbol(sql, tokens[index]))
            {
                case '(':
                    depth++;
                    break;
                case ')':
                    depth--;
                    if (depth == 0)
                    {
                        return index + 1;
                    }
                    break;
            }
        }
        return tokens.Length;
    }

    private static int AfterClauseName(string sql, ReadOnlySpan<SqlToken> tokens, int start, string keyword)
    {
        for (int index = start + 1; index < tokens.Length - 1; index++)
        {
            if (IsWord(sql, tokens, index, keyword))
            {
                return index + 2;
            }
        }
        return tokens.Length;
    }

    private static bool IsWord(string sql, ReadOnlySpan<SqlToken> tokens, int index, string word) =>
        index < tokens.Length && SqlStatementLocator.IsWord(sql, tokens[index], word);

    private static char SymbolAt(string sql, ReadOnlySpan<SqlToken> tokens, int index) =>
        index < tokens.Length ? Symbol(sql, tokens[index]) : '\0';

    private static char Symbol(string sql, SqlToken token) =>
        token is { Kind: SqlTokenKind.Symbol, Length: 1 } ? sql[token.Start] : '\0';
}
