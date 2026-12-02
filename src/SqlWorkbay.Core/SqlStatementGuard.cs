using static SqlWorkbay.Core.SqlStatementLocator;

namespace SqlWorkbay.Core;

public sealed record SqlStatementGuardRules(
    bool CheckCteBodies = false,
    Func<string, ReadOnlySpan<SqlToken>, ReadOnlySpan<SqlToken>>? UnwrapCommand = null,
    Func<string, ReadOnlySpan<SqlToken>, int, int>? AfterCteBody = null);

public static class SqlStatementGuard
{
    public static bool RequiresConfirmation(string Sql, IEnumerable<SqlToken> Tokens, bool SingleStatement = false,
        SqlStatementGuardRules? Rules = null)
    {
        var Code = Tokens.Where(Token => Token.Kind != SqlTokenKind.Comment).ToArray();
        if (SingleStatement)
        {
            return CheckStatement(Sql, Code, Rules);
        }

        int Depth = 0;
        int Start = 0;
        for (int Index = 0; Index < Code.Length; Index++)
        {
            switch (SymbolAt(Sql, Code, Index))
            {
                case '(':
                    Depth++;
                    break;
                case ')':
                    Depth = Math.Max(0, Depth - 1);
                    break;
                case ';' when Depth == 0:
                    if (CheckStatement(Sql, Code.AsSpan(Start, Index - Start), Rules))
                    {
                        return true;
                    }
                    Start = Index + 1;
                    break;
            }
        }
        return CheckStatement(Sql, Code.AsSpan(Start), Rules);
    }

    private static bool CheckStatement(string Sql, ReadOnlySpan<SqlToken> Tokens, SqlStatementGuardRules? Rules)
    {
        if (Rules?.UnwrapCommand is { } Unwrap)
        {
            Tokens = Unwrap(Sql, Tokens);
        }
        if (!IsWord(Sql, Tokens, 0, "WITH"))
        {
            return CheckCommand(Sql, Tokens);
        }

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
                if (Rules?.CheckCteBodies == true)
                {
                    int BodyEnd = SymbolAt(Sql, Statement, Index - 1) == ')' ? Index - 1 : Index;
                    Pending.Push((Range.Start + Body, Range.Start + BodyEnd));
                }
                if (Rules?.AfterCteBody is { } ContinueCte)
                {
                    Index = ContinueCte(Sql, Statement, Index);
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
            Index = SymbolAt(Sql, Tokens, Index) == '(' ? AfterParentheses(Sql, Tokens, Index) : Index + 1;
        }
        return true;
    }
}
