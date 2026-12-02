namespace SqlWorkbay.Core;

public static class SqlStatementGuard
{
    public static bool RequiresConfirmation(string Sql, IEnumerable<SqlToken> Tokens, bool SingleStatement = false)
    {
        var Code = Tokens.Where(Token => Token.Kind != SqlTokenKind.Comment).ToArray();
        if (SingleStatement)
        {
            return CheckStatement(Sql, Code);
        }

        int Depth = 0;
        int Start = 0;
        for (int Index = 0; Index < Code.Length; Index++)
        {
            switch (Symbol(Sql, Code[Index]))
            {
                case '(':
                    Depth++;
                    break;
                case ')':
                    Depth = Math.Max(0, Depth - 1);
                    break;
                case ';' when Depth == 0:
                    if (CheckStatement(Sql, Code.AsSpan(Start, Index - Start)))
                    {
                        return true;
                    }
                    Start = Index + 1;
                    break;
            }
        }
        return CheckStatement(Sql, Code.AsSpan(Start));
    }

    private static bool CheckStatement(string Sql, ReadOnlySpan<SqlToken> Tokens)
    {
        if (IsWord(Sql, Tokens, 0, "EXPLAIN"))
        {
            Tokens = ExplainedCommand(Sql, Tokens);
        }
        if (!IsWord(Sql, Tokens, 0, "WITH"))
        {
            return CheckCommand(Sql, Tokens);
        }

        // PostgreSQL can execute data changes inside a CTE as well as in its main statement.
        var Pending = new Stack<(int Start, int End)>();
        Pending.Push((0, Tokens.Length));
        while (Pending.TryPop(out var Range))
        {
            var Statement = Tokens[Range.Start..Range.End];
            if (!IsWord(Sql, Statement, 0, "WITH"))
            {
                if (CheckCommand(Sql, Statement))
                {
                    return true;
                }
                continue;
            }

            int Index = IsWord(Sql, Statement, 1, "RECURSIVE") ? 2 : 1;
            while (Index < Statement.Length)
            {
                Index++; // CTE name
                if (SymbolAt(Sql, Statement, Index) == '(')
                {
                    Index = AfterParentheses(Sql, Statement, Index);
                }
                if (!IsWord(Sql, Statement, Index, "AS"))
                {
                    break;
                }
                Index++;
                if (IsWord(Sql, Statement, Index, "NOT"))
                {
                    Index++;
                }
                if (IsWord(Sql, Statement, Index, "MATERIALIZED"))
                {
                    Index++;
                }
                if (SymbolAt(Sql, Statement, Index) != '(')
                {
                    break;
                }

                int Body = Index + 1;
                Index = AfterParentheses(Sql, Statement, Index);
                int BodyEnd = SymbolAt(Sql, Statement, Index - 1) == ')' ? Index - 1 : Index;
                Pending.Push((Range.Start + Body, Range.Start + BodyEnd));
                if (IsWord(Sql, Statement, Index, "SEARCH"))
                {
                    Index = AfterClauseName(Sql, Statement, Index, "SET");
                }
                if (IsWord(Sql, Statement, Index, "CYCLE"))
                {
                    Index = AfterClauseName(Sql, Statement, Index, "USING");
                }
                if (SymbolAt(Sql, Statement, Index) != ',')
                {
                    Pending.Push((Range.Start + Index, Range.End));
                    break;
                }
                Index++;
            }
        }
        return false;
    }

    private static ReadOnlySpan<SqlToken> ExplainedCommand(string Sql, ReadOnlySpan<SqlToken> Tokens)
    {
        if (IsAnalyze(Sql, Tokens, 1))
        {
            return Tokens[(IsWord(Sql, Tokens, 2, "VERBOSE") ? 3 : 2)..];
        }
        if (SymbolAt(Sql, Tokens, 1) == '(')
        {
            int Command = AfterParentheses(Sql, Tokens, 1);
            for (int Index = 2; Index < Command - 1; Index++)
            {
                if (IsAnalyze(Sql, Tokens, Index) && (Index == 2 || SymbolAt(Sql, Tokens, Index - 1) == ','))
                {
                    var Value = Sql.AsSpan(Tokens[Index + 1].Start, Tokens[Index + 1].Length).Trim('\'').Trim('"');
                    if (!Value.Equals("FALSE", StringComparison.OrdinalIgnoreCase) &&
                        !Value.Equals("OFF", StringComparison.OrdinalIgnoreCase) &&
                        !Value.Equals("NO", StringComparison.OrdinalIgnoreCase) && !Value.SequenceEqual("0"))
                    {
                        return Tokens[Command..];
                    }
                }
            }
        }
        return [];
    }

    private static bool IsAnalyze(string Sql, ReadOnlySpan<SqlToken> Tokens, int Index) =>
        IsWord(Sql, Tokens, Index, "ANALYZE") || IsWord(Sql, Tokens, Index, "ANALYSE");

    private static bool CheckCommand(string Sql, ReadOnlySpan<SqlToken> Tokens)
    {
        if (IsWord(Sql, Tokens, 0, "DROP") || IsWord(Sql, Tokens, 0, "TRUNCATE"))
        {
            return true;
        }
        if (!IsWord(Sql, Tokens, 0, "UPDATE") && !IsWord(Sql, Tokens, 0, "DELETE"))
        {
            return false;
        }

        for (int Index = 1; Index < Tokens.Length;)
        {
            if (IsWord(Sql, Tokens, Index, "WHERE"))
            {
                return false;
            }
            Index = Symbol(Sql, Tokens[Index]) == '(' ? AfterParentheses(Sql, Tokens, Index) : Index + 1;
        }
        return true;
    }

    private static int AfterParentheses(string Sql, ReadOnlySpan<SqlToken> Tokens, int Opening)
    {
        int Depth = 1;
        for (int Index = Opening + 1; Index < Tokens.Length; Index++)
        {
            switch (Symbol(Sql, Tokens[Index]))
            {
                case '(':
                    Depth++;
                    break;
                case ')':
                    Depth--;
                    if (Depth == 0)
                    {
                        return Index + 1;
                    }
                    break;
            }
        }
        return Tokens.Length;
    }

    private static int AfterClauseName(string Sql, ReadOnlySpan<SqlToken> Tokens, int Start, string Keyword)
    {
        for (int Index = Start + 1; Index < Tokens.Length - 1; Index++)
        {
            if (IsWord(Sql, Tokens, Index, Keyword))
            {
                return Index + 2;
            }
        }
        return Tokens.Length;
    }

    private static bool IsWord(string Sql, ReadOnlySpan<SqlToken> Tokens, int Index, string Word) =>
        Index < Tokens.Length && SqlStatementLocator.IsWord(Sql, Tokens[Index], Word);

    private static char SymbolAt(string Sql, ReadOnlySpan<SqlToken> Tokens, int Index) =>
        Index < Tokens.Length ? Symbol(Sql, Tokens[Index]) : '\0';

    private static char Symbol(string Sql, SqlToken Token) =>
        Token is { Kind: SqlTokenKind.Symbol, Length: 1 } ? Sql[Token.Start] : '\0';
}
