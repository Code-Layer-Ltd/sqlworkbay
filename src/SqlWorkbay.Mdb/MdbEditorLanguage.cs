using SqlWorkbay.Core;

namespace SqlWorkbay.Mdb;

public static class MdbEditorLanguage
{
    public static IReadOnlyList<string> Keywords { get; } = Array.AsReadOnly(
    [
        "AND", "AS", "ASC", "BY", "DESC", "FALSE", "FROM", "IS", "LIKE", "NOT", "NULL", "ORDER", "SELECT", "TOP", "TRUE", "WHERE"
    ]);

    public static IReadOnlyList<string> Functions { get; } = Array.Empty<string>();

    private static readonly HashSet<string> KeywordNames = new(Keywords, StringComparer.OrdinalIgnoreCase);

    public static SqlTextSpan? FindCurrentStatement(string Sql, int Caret, CancellationToken Token) =>
        SqlStatementLocator.FindLexical(Sql, Caret, Tokenize(Sql, Token), Token);

    public static SqlToken[] Tokenize(string Sql, CancellationToken Token = default)
    {
        var Tokens = new List<SqlToken>();
        var Keywords = KeywordNames.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int End = 0; End < Sql.Length;)
        {
            Token.ThrowIfCancellationRequested();
            int Start = End++;
            char Character = Sql[Start];
            if (char.IsWhiteSpace(Character))
            {
                continue;
            }

            var Kind = SqlTokenKind.Symbol;
            bool Complete = true;
            if (Character == '-' && End < Sql.Length && Sql[End] == '-')
            {
                int Newline = Sql.AsSpan(End + 1).IndexOfAny('\r', '\n');
                End = Newline < 0 ? Sql.Length : End + 1 + Newline;
                Kind = SqlTokenKind.Comment;
            }
            else if (Character == '/' && End < Sql.Length && Sql[End] == '*')
            {
                int Close = Sql.IndexOf("*/", End + 1, StringComparison.Ordinal);
                Complete = Close >= 0;
                End = Complete ? Close + 2 : Sql.Length;
                Kind = SqlTokenKind.Comment;
            }
            else if (Character is '[' or '\'' or '"' or '#')
            {
                char Delimiter = Character == '[' ? ']' : Character;
                Complete = ReadDelimited(Sql, ref End, Delimiter);
                Kind = Character == '[' ? SqlTokenKind.QuotedIdentifier : SqlTokenKind.String;
            }
            else if (char.IsLetter(Character) || Character == '_')
            {
                while (End < Sql.Length && (char.IsLetterOrDigit(Sql[End]) || Sql[End] == '_'))
                {
                    End++;
                }
                Kind = Keywords.Contains(Sql.AsSpan(Start, End - Start)) ? SqlTokenKind.Keyword : SqlTokenKind.Identifier;
            }
            else if (char.IsAsciiDigit(Character) || (Character == '.' && End < Sql.Length && char.IsAsciiDigit(Sql[End])))
            {
                End = ReadNumber(Sql, Start);
                Kind = SqlTokenKind.Number;
            }
            Tokens.Add(new SqlToken(Start, End - Start, Kind, Complete));
        }
        return Tokens.ToArray();
    }

    private static bool ReadDelimited(string Sql, ref int End, char Delimiter)
    {
        while (End < Sql.Length)
        {
            if (Sql[End++] != Delimiter)
            {
                continue;
            }
            if (Delimiter == '#' || End == Sql.Length || Sql[End] != Delimiter)
            {
                return true;
            }
            End++;
        }
        return false;
    }

    private static int ReadNumber(string Sql, int Index)
    {
        Index = ReadDigits(Sql, Index);
        if (Index < Sql.Length && Sql[Index] == '.')
        {
            Index = ReadDigits(Sql, Index + 1);
        }
        if (Index < Sql.Length && Sql[Index] is 'e' or 'E')
        {
            int Exponent = Index + 1;
            if (Exponent < Sql.Length && Sql[Exponent] is '+' or '-')
            {
                Exponent++;
            }
            int End = ReadDigits(Sql, Exponent);
            if (End > Exponent)
            {
                return End;
            }
        }
        return Index;
    }

    private static int ReadDigits(string Sql, int Index)
    {
        while (Index < Sql.Length && char.IsAsciiDigit(Sql[Index]))
        {
            Index++;
        }
        return Index;
    }
}
