using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal static partial class SqlQueryFormatter
{
    private static readonly HashSet<string> MySqlSelectModifiers = new(
        ["ALL", "DISTINCT", "DISTINCTROW", "HIGH_PRIORITY", "STRAIGHT_JOIN", "SQL_SMALL_RESULT", "SQL_BIG_RESULT",
            "SQL_BUFFER_RESULT", "SQL_NO_CACHE", "SQL_CALC_FOUND_ROWS"], StringComparer.OrdinalIgnoreCase);

    private enum ClauseGap { Default, Tight, Inline, Indented }
    private enum ClauseKind { None, Projection, Predicate }

    private struct ClauseLayout
    {
        internal ClauseGap Gap;
        internal int IndentChange;
    }

    private struct ClauseScope
    {
        internal bool IsQuery;
        internal bool AwaitingJoinCondition;
        internal ClauseKind Kind;
        internal int BodyStart;
        internal bool HasMultipleItems;
        internal int PendingBetween;
        internal int CaseDepth;
    }

    private static ClauseLayout[] FindClauseLayout(string Sql, DatabaseEngine Engine, SqlToken[] Tokens, string?[] Words)
    {
        var Layout = new ClauseLayout[Tokens.Length + 1];
        var Parents = new Stack<ClauseScope>();
        var Scope = new ClauseScope { IsQuery = true };
        bool SquareBrackets = Engine == DatabaseEngine.PostgreSql;
        for (int I = 0; I < Tokens.Length; I++)
        {
            var Token = Tokens[I];
            if (Token.Kind == SqlTokenKind.Comment)
            {
                continue;
            }
            if (Token.Kind == SqlTokenKind.BatchSeparator)
            {
                FinishScopes(I);
                Scope = new ClauseScope { IsQuery = true };
                continue;
            }

            if ((IsSymbol(Sql, Token, ')') || (SquareBrackets && IsSymbol(Sql, Token, ']'))) && Parents.TryPop(out var Parent))
            {
                FinishClause(I);
                Scope = Parent;
                continue;
            }

            if (Scope.IsQuery && I >= Scope.BodyStart)
            {
                string? Word = Words[I];
                if (Word == "CASE")
                {
                    Scope.CaseDepth++;
                }
                else if (Scope.CaseDepth > 0)
                {
                    // MySQL also accepts END as an identifier, so its formatter preserves the original casing.
                    if (Word == "END" || (Engine == DatabaseEngine.MySql && IsMySqlCaseEnd(Sql, Tokens, Words, I)))
                    {
                        Scope.CaseDepth--;
                    }
                }
                else if (Word is "SELECT" or "WHERE" or "JOIN" or "USING" || (Word == "ON" && Scope.AwaitingJoinCondition) ||
                    IsClauseBoundary(Sql, Tokens, Words, I))
                {
                    FinishClause(I);
                    Scope.AwaitingJoinCondition = Word == "JOIN";
                    Scope.Kind = Word switch
                    {
                        "SELECT" => ClauseKind.Projection,
                        "ON" or "WHERE" => ClauseKind.Predicate,
                        _ => ClauseKind.None
                    };
                    if (Word == "ON")
                    {
                        Layout[I].Gap = ClauseGap.Inline;
                    }
                    Scope.BodyStart = Scope.Kind == ClauseKind.Projection
                        ? FindProjectionStart(Sql, Engine, Tokens, Words, I)
                        : NextCode(Tokens, I);
                }
                else if (Scope.Kind == ClauseKind.Projection && IsSymbol(Sql, Token, ','))
                {
                    int Next = NextCode(Tokens, I);
                    if (Next < Tokens.Length && !IsSymbol(Sql, Tokens[Next], ')') && !IsClauseBoundary(Sql, Tokens, Words, Next))
                    {
                        Layout[I].Gap = ClauseGap.Tight;
                        BreakBeforeItem(Next);
                    }
                }
                else if (Scope.Kind == ClauseKind.Predicate)
                {
                    if (Word == "BETWEEN")
                    {
                        Scope.PendingBetween++;
                    }
                    else if (Word == "AND" && Scope.PendingBetween > 0)
                    {
                        // This AND separates the bounds of BETWEEN.
                        Scope.PendingBetween--;
                    }
                    else if (Word is "AND" or "OR" && I > Scope.BodyStart)
                    {
                        int Next = NextCode(Tokens, I);
                        if (Next < Tokens.Length && !IsSymbol(Sql, Tokens[Next], ')') && !IsClauseBoundary(Sql, Tokens, Words, Next))
                        {
                            BreakBeforeItem(I);
                            Layout[Next].Gap = ClauseGap.Inline;
                        }
                    }
                }
            }

            bool OpeningParenthesis = IsSymbol(Sql, Token, '(');
            if (OpeningParenthesis || (SquareBrackets && IsSymbol(Sql, Token, '[')))
            {
                Parents.Push(Scope);
                Scope = new ClauseScope { IsQuery = OpeningParenthesis && StartsSubquery(Tokens, Words, I) };
            }
        }

        FinishScopes(Tokens.Length);
        return Layout;

        void BreakBeforeItem(int Index)
        {
            Scope.HasMultipleItems = true;
            Layout[Index].Gap = ClauseGap.Indented;
        }

        void FinishClause(int End)
        {
            if (Scope.Kind != ClauseKind.None && Scope.BodyStart < End)
            {
                Layout[Scope.BodyStart].Gap = Scope.HasMultipleItems ? ClauseGap.Indented : ClauseGap.Inline;
                if (Scope.HasMultipleItems)
                {
                    // Carry the continuation indent through any subqueries inside this item.
                    Layout[Scope.BodyStart].IndentChange++;
                    Layout[End].IndentChange--;
                }
            }
            Scope.Kind = ClauseKind.None;
            Scope.HasMultipleItems = false;
            Scope.PendingBetween = 0;
        }

        void FinishScopes(int End)
        {
            FinishClause(End);
            while (Parents.TryPop(out Scope))
            {
                FinishClause(End);
            }
        }
    }

    private static bool IsClauseBoundary(string Sql, SqlToken[] Tokens, string?[] Words, int I) =>
        Tokens[I].Kind == SqlTokenKind.BatchSeparator || IsSymbol(Sql, Tokens[I], ';') ||
        Words[I] is "INTO" or "FOR" or "WINDOW" or "OPTION" || (I > 0 && StartsClause(Sql, Tokens, Words, I));

    private static bool IsMySqlCaseEnd(string Sql, SqlToken[] Tokens, string?[] Words, int I)
    {
        if (!SqlStatementLocator.IsWord(Sql, Tokens[I], "END"))
        {
            return false;
        }
        int Previous = I - 1;
        while (Previous >= 0 && Tokens[Previous].Kind == SqlTokenKind.Comment)
        {
            Previous--;
        }
        int Next = NextCode(Tokens, I);
        return Previous >= 0 && Words[Previous] is not ("CASE" or "WHEN" or "THEN" or "ELSE" or "AND" or "OR") &&
            (Tokens[Previous].Kind != SqlTokenKind.Symbol || IsSymbol(Sql, Tokens[Previous], ')')) &&
            (Next == Tokens.Length || !IsSymbol(Sql, Tokens[Next], '.'));
    }

    private static int FindProjectionStart(string Sql, DatabaseEngine Engine, SqlToken[] Tokens, string?[] Words, int Select)
    {
        int Start = NextCode(Tokens, Select);
        if (Engine == DatabaseEngine.MySql)
        {
            var Modifiers = MySqlSelectModifiers.GetAlternateLookup<ReadOnlySpan<char>>();
            while (Start < Tokens.Length && Tokens[Start].Kind is SqlTokenKind.Identifier or SqlTokenKind.Keyword &&
                Modifiers.Contains(Sql.AsSpan(Tokens[Start].Start, Tokens[Start].Length)))
            {
                int Next = NextCode(Tokens, Start);
                if (Next == Tokens.Length || IsSymbol(Sql, Tokens[Next], '.') || IsSymbol(Sql, Tokens[Next], ','))
                {
                    break;
                }
                Start = Next;
            }
            return Start;
        }

        if (Start < Tokens.Length && Words[Start] is "ALL" or "DISTINCT")
        {
            bool Distinct = Words[Start] == "DISTINCT";
            Start = NextCode(Tokens, Start);
            if (Engine == DatabaseEngine.PostgreSql && Distinct && Start < Tokens.Length && Words[Start] == "ON")
            {
                Start = NextCode(Tokens, Start);
                if (Start < Tokens.Length && IsSymbol(Sql, Tokens[Start], '('))
                {
                    Start = AfterParenthesizedModifier(Sql, Tokens, Start);
                }
            }
        }

        if (Engine is DatabaseEngine.SqlServer or DatabaseEngine.Mdb or DatabaseEngine.Odbc or DatabaseEngine.OleDb &&
            Start < Tokens.Length && Words[Start] == "TOP")
        {
            Start = NextCode(Tokens, Start);
            if (Start < Tokens.Length)
            {
                Start = IsSymbol(Sql, Tokens[Start], '(') ? AfterParenthesizedModifier(Sql, Tokens, Start) : NextCode(Tokens, Start);
            }
            if (Start < Tokens.Length && SqlStatementLocator.IsWord(Sql, Tokens[Start], "PERCENT"))
            {
                Start = NextCode(Tokens, Start);
            }
            if (Start < Tokens.Length && Words[Start] == "WITH")
            {
                int Ties = NextCode(Tokens, Start);
                if (Ties < Tokens.Length && SqlStatementLocator.IsWord(Sql, Tokens[Ties], "TIES"))
                {
                    Start = NextCode(Tokens, Ties);
                }
            }
        }

        return Start;
    }

    private static int AfterParenthesizedModifier(string Sql, SqlToken[] Tokens, int Opening)
    {
        int Depth = 1;
        for (int I = Opening + 1; I < Tokens.Length; I++)
        {
            if (IsSymbol(Sql, Tokens[I], '('))
            {
                Depth++;
            }
            else if (IsSymbol(Sql, Tokens[I], ')') && --Depth == 0)
            {
                return NextCode(Tokens, I);
            }
        }
        return Tokens.Length;
    }

    private static bool StartsSubquery(SqlToken[] Tokens, string?[] Words, int Opening)
    {
        int Next = NextCode(Tokens, Opening);
        return Next < Tokens.Length && Words[Next] is "SELECT" or "WITH" or "VALUES";
    }

    private static int NextCode(SqlToken[] Tokens, int Index)
    {
        do
        {
            Index++;
        } while (Index < Tokens.Length && Tokens[Index].Kind == SqlTokenKind.Comment);
        return Index;
    }
}
