using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public static partial class MySqlEditorLanguage
{
    public static SqlTextSpan? FindCurrentStatement(string sql, int caret, CancellationToken token)
    {
        var standard = Locate(ansiQuotes: false, noBackslashEscapes: false);
        if (standard is null || !sql.Contains('\\'))
        {
            return standard;
        }

        // The tab can change its SQL mode. Only execute when the statement boundaries are unambiguous in every mode.
        return standard == Locate(ansiQuotes: true, noBackslashEscapes: false) &&
            standard == Locate(ansiQuotes: false, noBackslashEscapes: true) ? standard : null;

        SqlTextSpan? Locate(bool ansiQuotes, bool noBackslashEscapes) =>
            SqlStatementLocator.FindLexical(sql, caret, ToSharedTokens(Tokenize(sql, ansiQuotes, noBackslashEscapes, token)), token,
                statement => Ambiguous(sql, statement));
    }

    private static bool Ambiguous(string sql, ReadOnlySpan<SqlToken> statement)
    {
        bool firstCode = true;
        bool create = false;
        foreach (var lexeme in statement)
        {
            var text = sql.AsSpan(lexeme.Start, lexeme.Length);
            if (lexeme.Kind == SqlTokenKind.Comment)
            {
                if (text.StartsWith("/*!", StringComparison.Ordinal))
                {
                    return true;
                }
                continue;
            }
            if (SqlStatementLocator.IsWord(sql, lexeme, "DELIMITER"))
            {
                var previous = sql.AsSpan(0, lexeme.Start);
                int lineStart = previous.LastIndexOfAny('\r', '\n') + 1;
                if (firstCode || previous[lineStart..].IsWhiteSpace())
                {
                    return true;
                }
            }
            if (firstCode)
            {
                create = SqlStatementLocator.IsWord(sql, lexeme, "CREATE");
                firstCode = false;
            }
            else if (create && lexeme.Kind is SqlTokenKind.Keyword or SqlTokenKind.Identifier)
            {
                if (text.Equals("PROCEDURE", StringComparison.OrdinalIgnoreCase) || text.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase) ||
                    text.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase) || text.Equals("EVENT", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }
}
