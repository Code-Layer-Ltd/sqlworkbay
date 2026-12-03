namespace SqlWorkbay.Core;

public readonly record struct SqlDiagnostic(SqlTextSpan Range, string Message);

public static class SqlErrorLocation
{
    public static SqlTextSpan? FindUniqueToken(string Sql, ReadOnlySpan<SqlToken> Tokens, ReadOnlySpan<char> Text)
    {
        SqlTextSpan? Match = null;
        foreach (var Token in Tokens)
        {
            if (Token.Kind != SqlTokenKind.Comment && Sql.AsSpan(Token.Start, Token.Length).SequenceEqual(Text))
            {
                if (Match is not null)
                {
                    return null;
                }
                Match = new SqlTextSpan(Token.Start, Token.Length);
            }
        }
        return Match;
    }

    public static SqlTextSpan? AtOffset(string Sql, ReadOnlySpan<SqlToken> Tokens, int Offset)
    {
        if ((uint)Offset > (uint)Sql.Length)
        {
            return null;
        }

        SqlTextSpan? Previous = null;
        foreach (var Token in Tokens)
        {
            if (Token.Start > Offset)
            {
                break;
            }
            if (Token.Kind != SqlTokenKind.Comment)
            {
                Previous = new SqlTextSpan(Token.Start, Token.Length);
                if (Offset < Token.End)
                {
                    break;
                }
            }
        }
        return Previous;
    }
}
