namespace SqlWorkbay.MySql;

internal static class MySqlLexicalRules
{
    internal static bool IsIdentifierCharacter(char Character) =>
        char.IsAsciiLetterOrDigit(Character) || Character is '_' or '$' || Character >= '\u0080';

    internal static bool IsLineComment(string Sql, int Index, int End) =>
        Sql[Index] == '#' || (Sql[Index] == '-' && Index + 1 < End && Sql[Index + 1] == '-' &&
            (Index + 2 == End || (char.IsAscii(Sql[Index + 2]) &&
                (char.IsWhiteSpace(Sql[Index + 2]) || char.IsControl(Sql[Index + 2])))));

    internal static bool SkipQuoted(string Sql, ref int Index, int End, char Quote, bool BackslashEscapes)
    {
        while (Index < End)
        {
            char Current = Sql[Index++];
            if (Current == '\\' && BackslashEscapes && Index < End)
            {
                Index++;
            }
            else if (Current == Quote)
            {
                if (Index == End || Sql[Index] != Quote)
                {
                    return true;
                }
                Index++;
            }
        }

        return false;
    }
}
