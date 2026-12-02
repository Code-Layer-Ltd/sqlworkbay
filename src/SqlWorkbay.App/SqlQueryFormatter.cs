using System.Text;
using SqlWorkbay.Core;
using SqlWorkbay.Sqlite;

namespace SqlWorkbay.App;

internal static partial class SqlQueryFormatter
{
    private static readonly HashSet<string> Keywords = new(
        ("ALL AND AS ASC BETWEEN BY CASE CROSS DELETE DESC DISTINCT ELSE END EXCEPT EXISTS FALSE FETCH FOR FROM FULL GROUP " +
         "HAVING IN INNER INSERT INTERSECT INTO IS JOIN LEFT LIKE LIMIT NATURAL NOT NULL OFFSET ON OPTION OR ORDER OUTER " +
         "RECURSIVE RETURNING RIGHT SELECT SET THEN TOP TRUE UNION UPDATE USING VALUES WHEN WHERE WINDOW WITH").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    internal static (string Text, int Caret)? Format(string sql, DatabaseEngine engine, int selectionStart, int selectionLength)
    {
        int start = selectionLength == 0 ? 0 : selectionStart;
        int end = selectionLength == 0 ? sql.Length : selectionStart + selectionLength;
        var tokens = Tokenize(sql, engine);
        if (tokens.Length == 0 || !CanFormat(sql, engine, tokens))
        {
            return null;
        }

        var words = new string?[tokens.Length];
        var keywords = Keywords.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if ((token.Kind == SqlTokenKind.Keyword || engine == DatabaseEngine.Sqlite && token.Kind == SqlTokenKind.Identifier) &&
                (i == 0 || !IsNamePrefix(sql, tokens[i - 1])) &&
                (i + 1 == tokens.Length || !IsSymbol(sql, tokens[i + 1], '.')) &&
                keywords.TryGetValue(sql.AsSpan(token.Start, token.Length), out string? keyword) &&
                (engine != DatabaseEngine.MySql || keyword is not ("END" or "FULL" or "OFFSET")))
            {
                words[i] = keyword;
            }
        }

        int first = Array.FindIndex(tokens, token => token.End > start);
        int afterLast = Array.FindIndex(tokens, token => token.Start >= end);
        afterLast = afterLast < 0 ? tokens.Length : afterLast;
        // Tokenize the whole tab so a selection cannot expose text inside a literal or comment as SQL.
        if (first < 0 || first >= afterLast || tokens[first].Start < start || tokens[afterLast - 1].End > end)
        {
            return null;
        }

        var clauseLayout = FindClauseLayout(sql, engine, tokens, words);
        var operatorGaps = FindOperatorGaps(sql, tokens);
        var formatted = new StringBuilder(sql.Length);
        var parentheses = new Stack<bool>();
        int queryDepth = 0;
        int clauseDepth = 0;
        int caret = selectionStart;
        string newline = PreferredNewline(sql);
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            var content = sql.AsSpan(token.Start, token.Length);
            string? word = words[i];
            var layout = clauseLayout[i];
            clauseDepth += layout.IndentChange;
            bool closingQuery = IsSymbol(sql, token, ')') && parentheses.TryPop(out bool query) && query;
            if (closingQuery)
            {
                queryDepth--;
            }

            if (i > 0)
            {
                var previous = tokens[i - 1];
                var gap = sql.AsSpan(previous.End, token.Start - previous.End);
                int gapStart = formatted.Length;
                bool selected = i > first && i < afterLast;
                if (!selected || token.Kind == SqlTokenKind.Comment || token.Kind == SqlTokenKind.BatchSeparator)
                {
                    formatted.Append(gap);
                }
                else if (layout.Gap == ClauseGap.Indented || closingQuery || (parentheses.Count == 0 || parentheses.Peek()) &&
                    (StartsClause(sql, tokens, words, i) || IsSymbol(sql, previous, '(') || IsSymbol(sql, previous, ';')))
                {
                    int lastBreak = gap.LastIndexOfAny('\r', '\n');
                    formatted.Append(lastBreak < 0 ? newline : gap[..(lastBreak + 1)]);
                    formatted.Append('\t', Math.Min(queryDepth + clauseDepth, 16));
                }
                else if (layout.Gap is ClauseGap.Inline or ClauseGap.Tight && previous.Kind != SqlTokenKind.Comment)
                {
                    if (layout.Gap == ClauseGap.Inline)
                    {
                        formatted.Append(' ');
                    }
                }
                else if (gap.ContainsAny('\r', '\n') || previous.Kind == SqlTokenKind.Comment)
                {
                    formatted.Append(gap);
                }
                else if (!IsSymbol(sql, token, ',') && !IsSymbol(sql, token, ';') && !IsSymbol(sql, token, ')') &&
                    !IsSymbol(sql, previous, '(') && (!gap.IsEmpty || IsSymbol(sql, previous, ',') || operatorGaps[i]))
                {
                    formatted.Append(' ');
                }

                if (selectionLength == 0 && selectionStart > previous.End && selectionStart < token.Start)
                {
                    caret = gapStart + Math.Min(selectionStart - previous.End, formatted.Length - gapStart);
                }
            }
            else
            {
                formatted.Append(sql.AsSpan(0, token.Start));
            }

            if (selectionLength == 0 && selectionStart >= token.Start && selectionStart <= token.End)
            {
                caret = formatted.Length + selectionStart - token.Start;
            }
            formatted.Append(i >= first && i < afterLast && word is not null ? word : content);

            if (IsSymbol(sql, token, '('))
            {
                bool subquery = StartsSubquery(tokens, words, i);
                parentheses.Push(subquery);
                if (subquery)
                {
                    queryDepth++;
                }
            }
            else if (token.Kind == SqlTokenKind.BatchSeparator)
            {
                parentheses.Clear();
                queryDepth = 0;
            }
        }

        int lastEnd = tokens[^1].End;
        if (selectionLength == 0 && selectionStart > lastEnd)
        {
            caret = formatted.Length + selectionStart - lastEnd;
        }
        formatted.Append(sql.AsSpan(lastEnd));
        string result = formatted.ToString();
        if (result == sql)
        {
            return null;
        }

        // Reject layout changes that split or merge tokens or turn a word into a line-oriented client command.
        var formattedTokens = Tokenize(result, engine);
        if (!HasSameTokens(sql, tokens, result, formattedTokens, words, first, afterLast) || !CanFormat(result, engine, formattedTokens))
        {
            return null;
        }

        return (result, caret);
    }

    private static SqlToken[] Tokenize(string sql, DatabaseEngine engine) => engine == DatabaseEngine.Sqlite
        ? SqliteStatements.TokenizeForFormatting(sql, default)
        : DatabaseProviders.Get(engine).Dialect.Tokenize(sql, default);

    private static bool CanFormat(string sql, DatabaseEngine engine, SqlToken[] tokens)
    {
        int end = 0;
        bool statementStart = true;
        bool copyStatement = false;
        foreach (var token in tokens)
        {
            var content = sql.AsSpan(token.Start, token.Length);
            if (token.Start < end)
            {
                return false;
            }
            var gap = sql.AsSpan(end, token.Start - end);
            if (!IsWhitespace(gap) ||
                !token.Complete && (token.Kind != SqlTokenKind.Comment || content.StartsWith("/*", StringComparison.Ordinal)))
            {
                return false;
            }
            end = token.End;
            if (token.Kind == SqlTokenKind.Comment)
            {
                continue;
            }

            if (engine == DatabaseEngine.PostgreSql && statementStart)
            {
                copyStatement = SqlStatementLocator.IsWord(sql, token, "COPY");
            }
            // Client commands and raw COPY input have their own rules for whitespace and line endings.
            if (engine == DatabaseEngine.MySql && ((statementStart || gap.ContainsAny('\r', '\n')) &&
                    SqlStatementLocator.IsWord(sql, token, "DELIMITER") || IsSymbol(sql, token, '\\')) ||
                engine == DatabaseEngine.PostgreSql && (IsSymbol(sql, token, '\\') ||
                    copyStatement && SqlStatementLocator.IsWord(sql, token, "STDIN")) ||
                engine == DatabaseEngine.SqlServer && (IsSymbol(sql, token, ':') || content.StartsWith("$(", StringComparison.Ordinal)))
            {
                return false;
            }

            // A session can change whether a backslash escapes a regular string's quote.
            if (token.Kind == SqlTokenKind.String && (engine == DatabaseEngine.MySql ||
                engine == DatabaseEngine.PostgreSql && content[0] == '\'') && HasEscapedQuote(content))
            {
                return false;
            }
            statementStart = IsSymbol(sql, token, ';') || token.Kind == SqlTokenKind.BatchSeparator;
        }
        return IsWhitespace(sql.AsSpan(end));
    }

    private static bool HasEscapedQuote(ReadOnlySpan<char> text)
    {
        // The delimiter is the first character in an ordinary quoted string.
        for (int i = 1; i + 1 < text.Length; i++)
        {
            if (text[i] == '\\' && text[++i] == text[0])
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsWhitespace(ReadOnlySpan<char> text) => !text.ContainsAnyExcept(" \t\r\n\f\v");

    private static bool StartsClause(string sql, SqlToken[] tokens, string?[] words, int i) => words[i] switch
    {
        "FROM" => words[i - 1] != "DISTINCT" || !(i >= 2 && words[i - 2] == "IS" ||
            i >= 3 && words[i - 2] == "NOT" && words[i - 3] == "IS"),
        "WHERE" or "HAVING" or "LIMIT" or "OFFSET" or "FETCH" or "RETURNING" or "VALUES" or "SET" or
            "UNION" or "INTERSECT" or "EXCEPT" => true,
        "SELECT" or "INSERT" or "UPDATE" or "DELETE" => IsSymbol(sql, tokens[i - 1], ')'),
        "GROUP" or "ORDER" => i + 1 < words.Length && words[i + 1] == "BY",
        "JOIN" => words[i - 1] is not ("LEFT" or "RIGHT" or "FULL" or "INNER" or "OUTER" or "CROSS" or "NATURAL"),
        "LEFT" or "RIGHT" or "FULL" or "INNER" or "CROSS" or "NATURAL" => words[i - 1] != "NATURAL" && IsJoin(words, i),
        _ => false
    };

    private static bool IsJoin(string?[] words, int i)
    {
        int next = i + 1;
        if (next < words.Length && words[i] == "NATURAL" && words[next] is "LEFT" or "RIGHT" or "FULL" or "INNER")
        {
            next++;
        }
        if (next < words.Length && words[next] == "OUTER")
        {
            next++;
        }
        return next < words.Length && words[next] == "JOIN";
    }

    private static bool[] FindOperatorGaps(string sql, SqlToken[] tokens)
    {
        var gaps = new bool[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
        {
            if (!IsOperator(tokens[i]))
            {
                continue;
            }
            int first = i;
            while (i + 1 < tokens.Length && tokens[i].End == tokens[i + 1].Start && IsOperator(tokens[i + 1]))
            {
                i++;
            }
            var text = sql.AsSpan(tokens[first].Start, tokens[i].End - tokens[first].Start);
            if (text is "=" or ">" or "<" or ">=" or "<=" or "<>" or "!=" or "<=>" or ":=" or "==")
            {
                gaps[first] = true;
                if (i + 1 < tokens.Length)
                {
                    gaps[i + 1] = true;
                }
            }
        }
        return gaps;

        bool IsOperator(SqlToken token) => token.Kind == SqlTokenKind.Symbol &&
            !sql.AsSpan(token.Start, token.Length).ContainsAnyExcept("!<>=~:+-*/%|&^#?@");
    }

    private static bool IsSymbol(string sql, SqlToken token, char symbol) =>
        token.Kind == SqlTokenKind.Symbol && token.Length == 1 && sql[token.Start] == symbol;

    private static bool IsNamePrefix(string sql, SqlToken token) =>
        token.Kind == SqlTokenKind.Symbol && token.Length == 1 && sql[token.Start] is '.' or ':' or '@' or '$';

    private static string PreferredNewline(string sql)
    {
        int index = sql.AsSpan().IndexOfAny('\r', '\n');
        return index >= 0 && sql[index] == '\n' ? "\n" : "\r\n";
    }

    private static bool HasSameTokens(string original, SqlToken[] before, string formatted, SqlToken[] after,
        string?[] words, int first, int afterLast)
    {
        if (before.Length != after.Length)
        {
            return false;
        }
        for (int i = 0; i < before.Length; i++)
        {
            ReadOnlySpan<char> expected = i >= first && i < afterLast && words[i] is { } word
                ? word : original.AsSpan(before[i].Start, before[i].Length);
            if (before[i].Kind != after[i].Kind || before[i].Complete != after[i].Complete ||
                !formatted.AsSpan(after[i].Start, after[i].Length).SequenceEqual(expected))
            {
                return false;
            }
        }
        return true;
    }
}
