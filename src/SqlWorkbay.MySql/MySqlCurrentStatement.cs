using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public static partial class MySqlEditorLanguage
{
    public static SqlTextSpan? FindCurrentStatement(string Sql, int Caret, CancellationToken Token) =>
        FindCurrentStatement(Sql, Caret, Token, AdditionalExecutableComment: null);

    internal static SqlTextSpan? FindCurrentStatement(string Sql, int Caret, CancellationToken Token, string? AdditionalExecutableComment)
    {
        var Standard = Locate(AnsiQuotes: false, NoBackslashEscapes: false);
        if (Standard is null || !Sql.Contains('\\'))
        {
            return Standard;
        }

        // The tab can change its SQL mode. Only execute when the statement boundaries are unambiguous in every mode.
        return Standard == Locate(AnsiQuotes: true, NoBackslashEscapes: false) &&
            Standard == Locate(AnsiQuotes: false, NoBackslashEscapes: true) ? Standard : null;

        SqlTextSpan? Locate(bool AnsiQuotes, bool NoBackslashEscapes) =>
            SqlStatementLocator.FindLexical(Sql, Caret, ToSharedTokens(Tokenize(Sql, AnsiQuotes, NoBackslashEscapes, Token)), Token,
                Statement => Ambiguous(Sql, Statement, AdditionalExecutableComment));
    }

    private static bool Ambiguous(string Sql, ReadOnlySpan<SqlToken> Statement, string? AdditionalExecutableComment)
    {
        bool FirstCode = true;
        bool Create = false;
        foreach (var Lexeme in Statement)
        {
            var Text = Sql.AsSpan(Lexeme.Start, Lexeme.Length);
            if (Lexeme.Kind == SqlTokenKind.Comment)
            {
                if (Text.StartsWith("/*!", StringComparison.Ordinal) ||
                    (AdditionalExecutableComment is not null && Text.StartsWith(AdditionalExecutableComment, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
                continue;
            }
            if (SqlStatementLocator.IsWord(Sql, Lexeme, "DELIMITER"))
            {
                var Previous = Sql.AsSpan(0, Lexeme.Start);
                int LineStart = Previous.LastIndexOfAny('\r', '\n') + 1;
                if (FirstCode || Previous[LineStart..].IsWhiteSpace())
                {
                    return true;
                }
            }
            if (FirstCode)
            {
                Create = SqlStatementLocator.IsWord(Sql, Lexeme, "CREATE");
                FirstCode = false;
            }
            else if (Create && Lexeme.Kind is SqlTokenKind.Keyword or SqlTokenKind.Identifier)
            {
                if (Text.Equals("PROCEDURE", StringComparison.OrdinalIgnoreCase) || Text.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase) ||
                    Text.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase) || Text.Equals("EVENT", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }
}
