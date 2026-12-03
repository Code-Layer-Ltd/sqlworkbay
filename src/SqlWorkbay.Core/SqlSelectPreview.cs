namespace SqlWorkbay.Core;

public static class SqlSelectPreview
{
    public static int? FindLimitPosition(string Sql, IEnumerable<SqlToken> Tokens)
    {
        int Depth = 0;
        int End = 0;
        bool Terminated = false;
        foreach (var Token in Tokens)
        {
            var Text = Sql.AsSpan(Token.Start, Token.Length);
            if (Token.Kind == SqlTokenKind.Comment)
            {
                if (!Token.Complete && !Text.StartsWith("--", StringComparison.Ordinal))
                {
                    return null;
                }
                continue;
            }
            if (!Token.Complete || Terminated || (End == 0 && !Text.Equals("SELECT", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }
            if (Token.Kind == SqlTokenKind.Keyword)
            {
                if (Text.Equals("INTO", StringComparison.OrdinalIgnoreCase) || Text.Equals("FOR", StringComparison.OrdinalIgnoreCase) ||
                    (Depth == 0 && (Text.Equals("LIMIT", StringComparison.OrdinalIgnoreCase) ||
                        Text.Equals("FETCH", StringComparison.OrdinalIgnoreCase))))
                {
                    return null;
                }
            }
            if (Token.Kind == SqlTokenKind.Symbol)
            {
                if (Text.SequenceEqual("("))
                {
                    Depth++;
                }
                else if (Text.SequenceEqual(")"))
                {
                    if (Depth == 0)
                    {
                        return null;
                    }
                    Depth--;
                }
                else if (Text.SequenceEqual(";"))
                {
                    if (Depth != 0)
                    {
                        return null;
                    }
                    Terminated = true;
                    continue;
                }
            }
            End = Token.Start + Token.Length;
        }
        return End > 0 && Depth == 0 ? End : null;
    }
}
