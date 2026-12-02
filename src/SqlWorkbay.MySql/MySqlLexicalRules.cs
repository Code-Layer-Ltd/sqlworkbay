namespace SqlWorkbay.MySql;

internal static class MySqlLexicalRules
{
    internal static bool IsIdentifierCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '_' or '$' || character >= '\u0080';

    internal static bool IsLineComment(string sql, int index, int end) =>
        sql[index] == '#' || (sql[index] == '-' && index + 1 < end && sql[index + 1] == '-' &&
            (index + 2 == end || char.IsAscii(sql[index + 2]) &&
                (char.IsWhiteSpace(sql[index + 2]) || char.IsControl(sql[index + 2]))));

    internal static bool SkipQuoted(string sql, ref int index, int end, char quote, bool backslashEscapes)
    {
        while (index < end)
        {
            char current = sql[index++];
            if (current == '\\' && backslashEscapes && index < end)
            {
                index++;
            }
            else if (current == quote)
            {
                if (index == end || sql[index] != quote)
                {
                    return true;
                }
                index++;
            }
        }

        return false;
    }
}
