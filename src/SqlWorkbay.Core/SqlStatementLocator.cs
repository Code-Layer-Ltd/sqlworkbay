namespace SqlWorkbay.Core;

public readonly record struct SqlTextSpan(int Start, int Length)
{
    public int End => Start + Length;
}

public static class SqlStatementLocator
{
    public static SqlTextSpan? FindLexical(string Sql, int Caret, SqlToken[] Tokens, CancellationToken Token,
        Func<ReadOnlySpan<SqlToken>, bool>? AmbiguousStatement = null)
    {
        int Start = -1;
        int FirstCode = -1;
        int End = 0;
        int Depth = 0;
        bool Incomplete = false;
        SqlTextSpan? Match = null;
        for (int Index = 0; Index < Tokens.Length; Index++)
        {
            Token.ThrowIfCancellationRequested();
            var Lexeme = Tokens[Index];
            if (Lexeme.Kind == SqlTokenKind.Comment)
            {
                if (Start < 0)
                {
                    Start = Index;
                }
                if (!Lexeme.Complete && Sql.AsSpan(Lexeme.Start, Lexeme.Length).StartsWith("/*", StringComparison.Ordinal))
                {
                    Incomplete = true;
                }
                continue;
            }

            var Text = Sql.AsSpan(Lexeme.Start, Lexeme.Length);
            if (Lexeme.Kind == SqlTokenKind.Symbol && Depth == 0 && Text.SequenceEqual(";"))
            {
                if (Ambiguous(Index))
                {
                    return null;
                }
                if (ContainsCaret(Lexeme.End))
                {
                    Match = new SqlTextSpan(Tokens[Start].Start, Lexeme.End - Tokens[Start].Start);
                }
                Start = FirstCode = -1;
                Incomplete = false;
                continue;
            }

            if (FirstCode < 0)
            {
                if (Lexeme.Start > Caret)
                {
                    return Match;
                }
                FirstCode = Index;
                if (Start < 0)
                {
                    Start = Index;
                }
            }
            if (Lexeme.Kind == SqlTokenKind.Symbol)
            {
                if (Text.SequenceEqual("("))
                {
                    Depth++;
                }
                else if (Text.SequenceEqual(")"))
                {
                    if (Depth == 0)
                    {
                        Incomplete = true;
                    }
                    else
                    {
                        Depth--;
                    }
                }
            }
            Incomplete |= !Lexeme.Complete;
            End = Lexeme.End;
        }

        if (Ambiguous(Tokens.Length))
        {
            return null;
        }
        return Depth == 0 && ContainsCaret(End) ? new SqlTextSpan(Tokens[Start].Start, End - Tokens[Start].Start) : Match;

        bool ContainsCaret(int StatementEnd) => FirstCode >= 0 && Caret >= Tokens[FirstCode].Start && Caret <= StatementEnd && !Incomplete;
        bool Ambiguous(int Last) => Start >= 0 && AmbiguousStatement?.Invoke(Tokens.AsSpan(Start, Last - Start)) == true;
    }

    public static int AfterParentheses(string Sql, ReadOnlySpan<SqlToken> Tokens, int Opening)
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

    public static bool IsWord(string Sql, ReadOnlySpan<SqlToken> Tokens, int Index, string Word) =>
        Index >= 0 && Index < Tokens.Length && IsWord(Sql, Tokens[Index], Word);

    public static char SymbolAt(string Sql, ReadOnlySpan<SqlToken> Tokens, int Index) =>
        Index >= 0 && Index < Tokens.Length ? Symbol(Sql, Tokens[Index]) : '\0';

    public static int NextCodeToken(ReadOnlySpan<SqlToken> Tokens, int Index)
    {
        do
        {
            Index++;
        } while (Index < Tokens.Length && Tokens[Index].Kind == SqlTokenKind.Comment);
        return Index;
    }

    private static char Symbol(string Sql, SqlToken Token) =>
        Token is { Kind: SqlTokenKind.Symbol, Length: 1 } ? Sql[Token.Start] : '\0';

    public static bool IsWord(string Sql, SqlToken Lexeme, string Word) =>
        Lexeme.Kind is SqlTokenKind.Keyword or SqlTokenKind.Identifier or SqlTokenKind.Function &&
        Sql.AsSpan(Lexeme.Start, Lexeme.Length).Equals(Word, StringComparison.OrdinalIgnoreCase);
}
