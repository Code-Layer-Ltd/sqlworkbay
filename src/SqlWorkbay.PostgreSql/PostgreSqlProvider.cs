using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.PostgreSql;

internal static class PostgreSqlProvider
{
    internal static DatabaseProvider Definition { get; } = new(DatabaseEngine.PostgreSql, "PostgreSQL", 5432,
        new(PostgreSqlEditorLanguage.Tokenize, PostgreSqlEditorLanguage.Keywords, PostgreSqlEditorLanguage.Functions,
            PostgreSqlEditorLanguage.QuoteIdentifier, PostgreSqlEditorLanguage.QualifiedName,
            PostgreSqlEditorLanguage.Preview, PostgreSqlEditorLanguage.MayChangeSchema, PostgreSqlEditorLanguage.FindCurrentStatement,
            SqlQueryFormatter.Create(PostgreSqlEditorLanguage.Tokenize, new(SquareBracketExpressions: true, ReadDistinctSuffix: ReadDistinctSuffix, CanFormat: CanFormat)),
            FindSyntaxError: PostgreSqlEditorLanguage.FindSyntaxError),
        "SELECT version() AS version, current_database() AS current_database;",
        DatabaseFeatures.Schemas | DatabaseFeatures.Views | DatabaseFeatures.Indexes, Request => new PostgreSqlDatabaseConnection(Request),
        AllowsDisabledTls: true, ReconnectToChangeDatabase: true, PreviewRequiresActiveDatabase: true, Icon: DatabaseIcon.Cylinder);

    private static int ReadDistinctSuffix(string Sql, SqlToken[] Tokens, string?[] Words, int Index)
    {
        if (Index >= Tokens.Length || Words[Index] != "ON")
        {
            return Index;
        }

        int Start = SqlStatementLocator.NextCodeToken(Tokens, Index);
        return SqlStatementLocator.SymbolAt(Sql, Tokens, Start) == '('
            ? SqlStatementLocator.NextCodeToken(Tokens, SqlStatementLocator.AfterParentheses(Sql, Tokens, Start) - 1)
            : Start;
    }

    private static bool CanFormat(string Sql, SqlToken[] Tokens)
    {
        bool StatementStart = true;
        bool CopyStatement = false;
        foreach (var Token in Tokens)
        {
            if (Token.Kind == SqlTokenKind.Comment)
            {
                continue;
            }

            if (StatementStart)
            {
                CopyStatement = SqlStatementLocator.IsWord(Sql, Token, "COPY");
            }
            var Text = Sql.AsSpan(Token.Start, Token.Length);
            if ((Token.Kind == SqlTokenKind.Symbol && Text.SequenceEqual("\\")) ||
                (CopyStatement && SqlStatementLocator.IsWord(Sql, Token, "STDIN")) ||
                (Token.Kind == SqlTokenKind.String && Text[0] == '\'' && SqlQueryFormatter.HasBackslashEscapedQuote(Text)))
            {
                return false;
            }
            StatementStart = (Token.Kind == SqlTokenKind.Symbol && Text.SequenceEqual(";")) || Token.Kind == SqlTokenKind.BatchSeparator;
        }
        return true;
    }
}
