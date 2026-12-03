namespace SqlWorkbay.Core;

public static class SqlSyntaxChecks
{
    public static SqlDiagnostic? FindError(string Sql, ReadOnlySpan<SqlToken> Tokens, CancellationToken Cancellation,
        bool AllowEmptySelectList = false, bool AllowUnterminatedBlockComment = false, bool CheckIdentifierBeforeFrom = false)
    {
        var OpenParentheses = new Stack<SqlToken>();
        SqlToken Previous = default;
        bool TopLevelSelect = false;
        bool NeedsExpression = false;
        for (int Index = 0; Index < Tokens.Length; Index++)
        {
            Cancellation.ThrowIfCancellationRequested();
            var Token = Tokens[Index];
            if (!Token.Complete && (Token.Kind is SqlTokenKind.String or SqlTokenKind.QuotedIdentifier ||
                (Token.Kind == SqlTokenKind.Comment && !AllowUnterminatedBlockComment && Sql.AsSpan(Token.Start).StartsWith("/*", StringComparison.Ordinal))))
            {
                return Diagnostic(Token, Token.Kind switch
                {
                    SqlTokenKind.String => "Close this string with its matching delimiter.",
                    SqlTokenKind.QuotedIdentifier => "Close this quoted name with its matching delimiter.",
                    _ => "Close this block comment with */."
                });
            }
            if (Token.Kind == SqlTokenKind.Comment)
            {
                continue;
            }

            char Symbol = SqlStatementLocator.SymbolAt(Sql, Tokens, Index);
            if (Symbol == ')')
            {
                if (!OpenParentheses.TryPop(out _))
                {
                    return Diagnostic(Token, "This closing parenthesis has no matching opening parenthesis.");
                }
                Previous = Token;
                continue;
            }
            if (OpenParentheses.Count == 0)
            {
                char PreviousSymbol = Previous is { Kind: SqlTokenKind.Symbol, Length: 1 } ? Sql[Previous.Start] : '\0';
                bool AtStart = Previous.Length == 0 || PreviousSymbol == ';';
                if (AtStart)
                {
                    if (CheckIdentifierBeforeFrom && Token.Kind == SqlTokenKind.Identifier &&
                        SqlStatementLocator.IsWord(Sql, Tokens, SqlStatementLocator.NextCodeToken(Tokens, Index), "FROM"))
                    {
                        return Diagnostic(Token, "Expected a SQL command before FROM.");
                    }
                    TopLevelSelect = SqlStatementLocator.IsWord(Sql, Token, "SELECT");
                }
                bool Clause = TopLevelSelect && PreviousSymbol != '.' && !SqlStatementLocator.IsWord(Sql, Previous, "AS") &&
                    (SqlStatementLocator.IsWord(Sql, Token, "FROM") || SqlStatementLocator.IsWord(Sql, Token, "WHERE"));
                if (TopLevelSelect && (Symbol is ',' or ';' || Clause) && NeedsExpression)
                {
                    return Diagnostic(Token, ExpectedAfter(Sql, Previous));
                }
                NeedsExpression = TopLevelSelect && (Clause || (AtStart && !AllowEmptySelectList) || Symbol is ',' or '+' or '-' or '=');
            }
            if (Symbol == '(')
            {
                OpenParentheses.Push(Token);
            }
            Previous = Token;
        }

        if (OpenParentheses.TryPeek(out var Opening))
        {
            return Diagnostic(Opening, "Add a closing parenthesis for this opening parenthesis.");
        }
        return NeedsExpression ? Diagnostic(Previous, ExpectedAfter(Sql, Previous)) : null;
    }

    private static string ExpectedAfter(string Sql, SqlToken Token)
    {
        if (SqlStatementLocator.IsWord(Sql, Token, "FROM"))
        {
            return "Expected a table name or subquery after FROM.";
        }
        if (SqlStatementLocator.IsWord(Sql, Token, "WHERE"))
        {
            return "Expected a condition after WHERE.";
        }
        if (SqlStatementLocator.IsWord(Sql, Token, "SELECT"))
        {
            return "Expected a column or expression after SELECT.";
        }
        return Sql[Token.Start] == ',' ? "Expected another item after the comma." : "Expected an expression after this operator.";
    }

    private static SqlDiagnostic Diagnostic(SqlToken Token, string Message) => new(new SqlTextSpan(Token.Start, Token.Length), Message);
}
