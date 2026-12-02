using System.Text;
using SqlWorkbay.Core;
using SqlWorkbay.Sqlite;

namespace SqlWorkbay.Providers;

internal static partial class SqlQueryFormatter
{
    private static readonly HashSet<string> Keywords = new(
        ("ALL AND AS ASC BETWEEN BY CASE CROSS DELETE DESC DISTINCT ELSE END EXCEPT EXISTS FALSE FETCH FOR FROM FULL GROUP " +
         "HAVING IN INNER INSERT INTERSECT INTO IS JOIN LEFT LIKE LIMIT NATURAL NOT NULL OFFSET ON OPTION OR ORDER OUTER " +
         "RECURSIVE RETURNING RIGHT SELECT SET THEN TOP TRUE UNION UPDATE USING VALUES WHEN WHERE WINDOW WITH").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    internal static (string Text, int Caret)? Format(string Sql, DatabaseEngine Engine, int SelectionStart, int SelectionLength)
    {
        int Start = SelectionLength == 0 ? 0 : SelectionStart;
        int End = SelectionLength == 0 ? Sql.Length : SelectionStart + SelectionLength;
        var Tokens = Tokenize(Sql, Engine);
        if (Tokens.Length == 0 || !CanFormat(Sql, Engine, Tokens))
        {
            return null;
        }

        var Words = new string?[Tokens.Length];
        var KeywordsValue = Keywords.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int I = 0; I < Tokens.Length; I++)
        {
            var Token = Tokens[I];
            if ((Token.Kind == SqlTokenKind.Keyword || (Engine == DatabaseEngine.Sqlite && Token.Kind == SqlTokenKind.Identifier)) &&
                (I == 0 || !IsNamePrefix(Sql, Tokens[I - 1])) &&
                (I + 1 == Tokens.Length || !IsSymbol(Sql, Tokens[I + 1], '.')) &&
                KeywordsValue.TryGetValue(Sql.AsSpan(Token.Start, Token.Length), out string? Keyword) &&
                (Engine != DatabaseEngine.MySql || Keyword is not ("END" or "FULL" or "OFFSET")))
            {
                Words[I] = Keyword;
            }
        }

        int First = Array.FindIndex(Tokens, Token => Token.End > Start);
        int AfterLast = Array.FindIndex(Tokens, Token => Token.Start >= End);
        AfterLast = AfterLast < 0 ? Tokens.Length : AfterLast;
        // Tokenize the whole tab so a selection cannot expose text inside a literal or comment as SQL.
        if (First < 0 || First >= AfterLast || Tokens[First].Start < Start || Tokens[AfterLast - 1].End > End)
        {
            return null;
        }

        var ClauseLayout = FindClauseLayout(Sql, Engine, Tokens, Words);
        var OperatorGaps = FindOperatorGaps(Sql, Tokens);
        var Formatted = new StringBuilder(Sql.Length);
        var Parentheses = new Stack<bool>();
        int QueryDepth = 0;
        int ClauseDepth = 0;
        int Caret = SelectionStart;
        string Newline = PreferredNewline(Sql);
        for (int I = 0; I < Tokens.Length; I++)
        {
            var Token = Tokens[I];
            var Content = Sql.AsSpan(Token.Start, Token.Length);
            string? Word = Words[I];
            var Layout = ClauseLayout[I];
            ClauseDepth += Layout.IndentChange;
            bool ClosingQuery = IsSymbol(Sql, Token, ')') && Parentheses.TryPop(out bool Query) && Query;
            if (ClosingQuery)
            {
                QueryDepth--;
            }

            if (I > 0)
            {
                var Previous = Tokens[I - 1];
                var Gap = Sql.AsSpan(Previous.End, Token.Start - Previous.End);
                int GapStart = Formatted.Length;
                bool Selected = I > First && I < AfterLast;
                if (!Selected || Token.Kind == SqlTokenKind.Comment || Token.Kind == SqlTokenKind.BatchSeparator)
                {
                    Formatted.Append(Gap);
                }
                else if (Layout.Gap == ClauseGap.Indented || ClosingQuery || ((Parentheses.Count == 0 || Parentheses.Peek()) &&
                    (StartsClause(Sql, Tokens, Words, I) || IsSymbol(Sql, Previous, '(') || IsSymbol(Sql, Previous, ';'))))
                {
                    int LastBreak = Gap.LastIndexOfAny('\r', '\n');
                    Formatted.Append(LastBreak < 0 ? Newline : Gap[..(LastBreak + 1)]);
                    Formatted.Append('\t', Math.Min(QueryDepth + ClauseDepth, 16));
                }
                else if (Layout.Gap is ClauseGap.Inline or ClauseGap.Tight && Previous.Kind != SqlTokenKind.Comment)
                {
                    if (Layout.Gap == ClauseGap.Inline)
                    {
                        Formatted.Append(' ');
                    }
                }
                else if (Gap.ContainsAny('\r', '\n') || Previous.Kind == SqlTokenKind.Comment)
                {
                    Formatted.Append(Gap);
                }
                else if (!IsSymbol(Sql, Token, ',') && !IsSymbol(Sql, Token, ';') && !IsSymbol(Sql, Token, ')') &&
                    !IsSymbol(Sql, Previous, '(') && (!Gap.IsEmpty || IsSymbol(Sql, Previous, ',') || OperatorGaps[I]))
                {
                    Formatted.Append(' ');
                }

                if (SelectionLength == 0 && SelectionStart > Previous.End && SelectionStart < Token.Start)
                {
                    Caret = GapStart + Math.Min(SelectionStart - Previous.End, Formatted.Length - GapStart);
                }
            }
            else
            {
                Formatted.Append(Sql.AsSpan(0, Token.Start));
            }

            if (SelectionLength == 0 && SelectionStart >= Token.Start && SelectionStart <= Token.End)
            {
                Caret = Formatted.Length + SelectionStart - Token.Start;
            }
            Formatted.Append(I >= First && I < AfterLast && Word is not null ? Word : Content);

            if (IsSymbol(Sql, Token, '('))
            {
                bool Subquery = StartsSubquery(Tokens, Words, I);
                Parentheses.Push(Subquery);
                if (Subquery)
                {
                    QueryDepth++;
                }
            }
            else if (Token.Kind == SqlTokenKind.BatchSeparator)
            {
                Parentheses.Clear();
                QueryDepth = 0;
            }
        }

        int LastEnd = Tokens[^1].End;
        if (SelectionLength == 0 && SelectionStart > LastEnd)
        {
            Caret = Formatted.Length + SelectionStart - LastEnd;
        }
        Formatted.Append(Sql.AsSpan(LastEnd));
        string Result = Formatted.ToString();
        if (Result == Sql)
        {
            return null;
        }

        // Reject layout changes that split or merge tokens or turn a word into a line-oriented client command.
        var FormattedTokens = Tokenize(Result, Engine);
        if (!HasSameTokens(Sql, Tokens, Result, FormattedTokens, Words, First, AfterLast) || !CanFormat(Result, Engine, FormattedTokens))
        {
            return null;
        }

        return (Result, Caret);
    }

    private static SqlToken[] Tokenize(string Sql, DatabaseEngine Engine) => Engine == DatabaseEngine.Sqlite
        ? SqliteStatements.TokenizeForFormatting(Sql, default)
        : DatabaseProviders.Get(Engine).Dialect.Tokenize(Sql, default);

    private static bool CanFormat(string Sql, DatabaseEngine Engine, SqlToken[] Tokens)
    {
        int End = 0;
        bool StatementStart = true;
        bool CopyStatement = false;
        foreach (var Token in Tokens)
        {
            var Content = Sql.AsSpan(Token.Start, Token.Length);
            if (Token.Start < End)
            {
                return false;
            }
            var Gap = Sql.AsSpan(End, Token.Start - End);
            if (!IsWhitespace(Gap) ||
                (!Token.Complete && (Token.Kind != SqlTokenKind.Comment || Content.StartsWith("/*", StringComparison.Ordinal))))
            {
                return false;
            }
            End = Token.End;
            if (Token.Kind == SqlTokenKind.Comment)
            {
                continue;
            }

            if (Engine == DatabaseEngine.PostgreSql && StatementStart)
            {
                CopyStatement = SqlStatementLocator.IsWord(Sql, Token, "COPY");
            }
            // Client commands and raw COPY input have their own rules for whitespace and line endings.
            if ((Engine == DatabaseEngine.MySql && (((StatementStart || Gap.ContainsAny('\r', '\n')) &&
                    SqlStatementLocator.IsWord(Sql, Token, "DELIMITER")) || IsSymbol(Sql, Token, '\\'))) ||
                (Engine == DatabaseEngine.PostgreSql && (IsSymbol(Sql, Token, '\\') ||
                    (CopyStatement && SqlStatementLocator.IsWord(Sql, Token, "STDIN")))) ||
                (Engine == DatabaseEngine.SqlServer && (IsSymbol(Sql, Token, ':') || Content.StartsWith("$(", StringComparison.Ordinal))))
            {
                return false;
            }

            // A session can change whether a backslash escapes a regular string's quote.
            if (Token.Kind == SqlTokenKind.String && (Engine == DatabaseEngine.MySql ||
                (Engine == DatabaseEngine.PostgreSql && Content[0] == '\'')) && HasEscapedQuote(Content))
            {
                return false;
            }
            StatementStart = IsSymbol(Sql, Token, ';') || Token.Kind == SqlTokenKind.BatchSeparator;
        }
        return IsWhitespace(Sql.AsSpan(End));
    }

    private static bool HasEscapedQuote(ReadOnlySpan<char> Text)
    {
        // The delimiter is the first character in an ordinary quoted string.
        for (int I = 1; I + 1 < Text.Length; I++)
        {
            if (Text[I] == '\\' && Text[++I] == Text[0])
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsWhitespace(ReadOnlySpan<char> Text) => !Text.ContainsAnyExcept(" \t\r\n\f\v");

    private static bool StartsClause(string Sql, SqlToken[] Tokens, string?[] Words, int I) => Words[I] switch
    {
        "FROM" => Words[I - 1] != "DISTINCT" || !((I >= 2 && Words[I - 2] == "IS") ||
            (I >= 3 && Words[I - 2] == "NOT" && Words[I - 3] == "IS")),
        "WHERE" or "HAVING" or "LIMIT" or "OFFSET" or "FETCH" or "RETURNING" or "VALUES" or "SET" or
            "UNION" or "INTERSECT" or "EXCEPT" => true,
        "SELECT" or "INSERT" or "UPDATE" or "DELETE" => IsSymbol(Sql, Tokens[I - 1], ')'),
        "GROUP" or "ORDER" => I + 1 < Words.Length && Words[I + 1] == "BY",
        "JOIN" => Words[I - 1] is not ("LEFT" or "RIGHT" or "FULL" or "INNER" or "OUTER" or "CROSS" or "NATURAL"),
        "LEFT" or "RIGHT" or "FULL" or "INNER" or "CROSS" or "NATURAL" => Words[I - 1] != "NATURAL" && IsJoin(Words, I),
        _ => false
    };

    private static bool IsJoin(string?[] Words, int I)
    {
        int Next = I + 1;
        if (Next < Words.Length && Words[I] == "NATURAL" && Words[Next] is "LEFT" or "RIGHT" or "FULL" or "INNER")
        {
            Next++;
        }
        if (Next < Words.Length && Words[Next] == "OUTER")
        {
            Next++;
        }
        return Next < Words.Length && Words[Next] == "JOIN";
    }

    private static bool[] FindOperatorGaps(string Sql, SqlToken[] Tokens)
    {
        var Gaps = new bool[Tokens.Length];
        for (int I = 0; I < Tokens.Length; I++)
        {
            if (!IsOperator(Tokens[I]))
            {
                continue;
            }
            int First = I;
            while (I + 1 < Tokens.Length && Tokens[I].End == Tokens[I + 1].Start && IsOperator(Tokens[I + 1]))
            {
                I++;
            }
            var Text = Sql.AsSpan(Tokens[First].Start, Tokens[I].End - Tokens[First].Start);
            if (Text is "=" or ">" or "<" or ">=" or "<=" or "<>" or "!=" or "<=>" or ":=" or "==")
            {
                Gaps[First] = true;
                if (I + 1 < Tokens.Length)
                {
                    Gaps[I + 1] = true;
                }
            }
        }
        return Gaps;

        bool IsOperator(SqlToken Token) => Token.Kind == SqlTokenKind.Symbol &&
            !Sql.AsSpan(Token.Start, Token.Length).ContainsAnyExcept("!<>=~:+-*/%|&^#?@");
    }

    private static bool IsSymbol(string Sql, SqlToken Token, char Symbol) =>
        Token.Kind == SqlTokenKind.Symbol && Token.Length == 1 && Sql[Token.Start] == Symbol;

    private static bool IsNamePrefix(string Sql, SqlToken Token) =>
        Token.Kind == SqlTokenKind.Symbol && Token.Length == 1 && Sql[Token.Start] is '.' or ':' or '@' or '$';

    private static string PreferredNewline(string Sql)
    {
        int Index = Sql.AsSpan().IndexOfAny('\r', '\n');
        return Index >= 0 && Sql[Index] == '\n' ? "\n" : "\r\n";
    }

    private static bool HasSameTokens(string Original, SqlToken[] Before, string Formatted, SqlToken[] After,
        string?[] Words, int First, int AfterLast)
    {
        if (Before.Length != After.Length)
        {
            return false;
        }
        for (int I = 0; I < Before.Length; I++)
        {
            ReadOnlySpan<char> Expected = I >= First && I < AfterLast && Words[I] is { } Word
                ? Word : Original.AsSpan(Before[I].Start, Before[I].Length);
            if (Before[I].Kind != After[I].Kind || Before[I].Complete != After[I].Complete ||
                !Formatted.AsSpan(After[I].Start, After[I].Length).SequenceEqual(Expected))
            {
                return false;
            }
        }
        return true;
    }
}
