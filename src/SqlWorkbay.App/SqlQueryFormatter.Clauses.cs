using SqlWorkbay.Core;

namespace SqlWorkbay.App;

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

    private static ClauseLayout[] FindClauseLayout(string sql, DatabaseEngine engine, SqlToken[] tokens, string?[] words)
    {
        var layout = new ClauseLayout[tokens.Length + 1];
        var parents = new Stack<ClauseScope>();
        var scope = new ClauseScope { IsQuery = true };
        bool squareBrackets = engine == DatabaseEngine.PostgreSql;
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Kind == SqlTokenKind.Comment)
            {
                continue;
            }
            if (token.Kind == SqlTokenKind.BatchSeparator)
            {
                FinishScopes(i);
                scope = new ClauseScope { IsQuery = true };
                continue;
            }

            if ((IsSymbol(sql, token, ')') || squareBrackets && IsSymbol(sql, token, ']')) && parents.TryPop(out var parent))
            {
                FinishClause(i);
                scope = parent;
                continue;
            }

            if (scope.IsQuery && i >= scope.BodyStart)
            {
                string? word = words[i];
                if (word == "CASE")
                {
                    scope.CaseDepth++;
                }
                else if (scope.CaseDepth > 0)
                {
                    // MySQL also accepts END as an identifier, so its formatter preserves the original casing.
                    if (word == "END" || engine == DatabaseEngine.MySql && IsMySqlCaseEnd(sql, tokens, words, i))
                    {
                        scope.CaseDepth--;
                    }
                }
                else if (word is "SELECT" or "WHERE" or "JOIN" or "USING" || word == "ON" && scope.AwaitingJoinCondition ||
                    IsClauseBoundary(sql, tokens, words, i))
                {
                    FinishClause(i);
                    scope.AwaitingJoinCondition = word == "JOIN";
                    scope.Kind = word switch
                    {
                        "SELECT" => ClauseKind.Projection,
                        "ON" or "WHERE" => ClauseKind.Predicate,
                        _ => ClauseKind.None
                    };
                    if (word == "ON")
                    {
                        layout[i].Gap = ClauseGap.Inline;
                    }
                    scope.BodyStart = scope.Kind == ClauseKind.Projection
                        ? FindProjectionStart(sql, engine, tokens, words, i)
                        : NextCode(tokens, i);
                }
                else if (scope.Kind == ClauseKind.Projection && IsSymbol(sql, token, ','))
                {
                    int next = NextCode(tokens, i);
                    if (next < tokens.Length && !IsSymbol(sql, tokens[next], ')') && !IsClauseBoundary(sql, tokens, words, next))
                    {
                        layout[i].Gap = ClauseGap.Tight;
                        BreakBeforeItem(next);
                    }
                }
                else if (scope.Kind == ClauseKind.Predicate)
                {
                    if (word == "BETWEEN")
                    {
                        scope.PendingBetween++;
                    }
                    else if (word == "AND" && scope.PendingBetween > 0)
                    {
                        // This AND separates the bounds of BETWEEN.
                        scope.PendingBetween--;
                    }
                    else if (word is "AND" or "OR" && i > scope.BodyStart)
                    {
                        int next = NextCode(tokens, i);
                        if (next < tokens.Length && !IsSymbol(sql, tokens[next], ')') && !IsClauseBoundary(sql, tokens, words, next))
                        {
                            BreakBeforeItem(i);
                            layout[next].Gap = ClauseGap.Inline;
                        }
                    }
                }
            }

            bool openingParenthesis = IsSymbol(sql, token, '(');
            if (openingParenthesis || squareBrackets && IsSymbol(sql, token, '['))
            {
                parents.Push(scope);
                scope = new ClauseScope { IsQuery = openingParenthesis && StartsSubquery(tokens, words, i) };
            }
        }

        FinishScopes(tokens.Length);
        return layout;

        void BreakBeforeItem(int index)
        {
            scope.HasMultipleItems = true;
            layout[index].Gap = ClauseGap.Indented;
        }

        void FinishClause(int end)
        {
            if (scope.Kind != ClauseKind.None && scope.BodyStart < end)
            {
                layout[scope.BodyStart].Gap = scope.HasMultipleItems ? ClauseGap.Indented : ClauseGap.Inline;
                if (scope.HasMultipleItems)
                {
                    // Carry the continuation indent through any subqueries inside this item.
                    layout[scope.BodyStart].IndentChange++;
                    layout[end].IndentChange--;
                }
            }
            scope.Kind = ClauseKind.None;
            scope.HasMultipleItems = false;
            scope.PendingBetween = 0;
        }

        void FinishScopes(int end)
        {
            FinishClause(end);
            while (parents.TryPop(out scope))
            {
                FinishClause(end);
            }
        }
    }

    private static bool IsClauseBoundary(string sql, SqlToken[] tokens, string?[] words, int i) =>
        tokens[i].Kind == SqlTokenKind.BatchSeparator || IsSymbol(sql, tokens[i], ';') ||
        words[i] is "INTO" or "FOR" or "WINDOW" or "OPTION" || i > 0 && StartsClause(sql, tokens, words, i);

    private static bool IsMySqlCaseEnd(string sql, SqlToken[] tokens, string?[] words, int i)
    {
        if (!SqlStatementLocator.IsWord(sql, tokens[i], "END"))
        {
            return false;
        }
        int previous = i - 1;
        while (previous >= 0 && tokens[previous].Kind == SqlTokenKind.Comment)
        {
            previous--;
        }
        int next = NextCode(tokens, i);
        return previous >= 0 && words[previous] is not ("CASE" or "WHEN" or "THEN" or "ELSE" or "AND" or "OR") &&
            (tokens[previous].Kind != SqlTokenKind.Symbol || IsSymbol(sql, tokens[previous], ')')) &&
            (next == tokens.Length || !IsSymbol(sql, tokens[next], '.'));
    }

    private static int FindProjectionStart(string sql, DatabaseEngine engine, SqlToken[] tokens, string?[] words, int select)
    {
        int start = NextCode(tokens, select);
        if (engine == DatabaseEngine.MySql)
        {
            var modifiers = MySqlSelectModifiers.GetAlternateLookup<ReadOnlySpan<char>>();
            while (start < tokens.Length && tokens[start].Kind is SqlTokenKind.Identifier or SqlTokenKind.Keyword &&
                modifiers.Contains(sql.AsSpan(tokens[start].Start, tokens[start].Length)))
            {
                int next = NextCode(tokens, start);
                if (next == tokens.Length || IsSymbol(sql, tokens[next], '.') || IsSymbol(sql, tokens[next], ','))
                {
                    break;
                }
                start = next;
            }
            return start;
        }

        if (start < tokens.Length && words[start] is "ALL" or "DISTINCT")
        {
            bool distinct = words[start] == "DISTINCT";
            start = NextCode(tokens, start);
            if (engine == DatabaseEngine.PostgreSql && distinct && start < tokens.Length && words[start] == "ON")
            {
                start = NextCode(tokens, start);
                if (start < tokens.Length && IsSymbol(sql, tokens[start], '('))
                {
                    start = AfterParenthesizedModifier(sql, tokens, start);
                }
            }
        }

        if (engine is DatabaseEngine.SqlServer or DatabaseEngine.Mdb or DatabaseEngine.Odbc or DatabaseEngine.OleDb &&
            start < tokens.Length && words[start] == "TOP")
        {
            start = NextCode(tokens, start);
            if (start < tokens.Length)
            {
                start = IsSymbol(sql, tokens[start], '(') ? AfterParenthesizedModifier(sql, tokens, start) : NextCode(tokens, start);
            }
            if (start < tokens.Length && SqlStatementLocator.IsWord(sql, tokens[start], "PERCENT"))
            {
                start = NextCode(tokens, start);
            }
            if (start < tokens.Length && words[start] == "WITH")
            {
                int ties = NextCode(tokens, start);
                if (ties < tokens.Length && SqlStatementLocator.IsWord(sql, tokens[ties], "TIES"))
                {
                    start = NextCode(tokens, ties);
                }
            }
        }

        return start;
    }

    private static int AfterParenthesizedModifier(string sql, SqlToken[] tokens, int opening)
    {
        int depth = 1;
        for (int i = opening + 1; i < tokens.Length; i++)
        {
            if (IsSymbol(sql, tokens[i], '('))
            {
                depth++;
            }
            else if (IsSymbol(sql, tokens[i], ')') && --depth == 0)
            {
                return NextCode(tokens, i);
            }
        }
        return tokens.Length;
    }

    private static bool StartsSubquery(SqlToken[] tokens, string?[] words, int opening)
    {
        int next = NextCode(tokens, opening);
        return next < tokens.Length && words[next] is "SELECT" or "WITH" or "VALUES";
    }

    private static int NextCode(SqlToken[] tokens, int index)
    {
        do
        {
            index++;
        } while (index < tokens.Length && tokens[index].Kind == SqlTokenKind.Comment);
        return index;
    }
}
