using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.Drivers;

internal sealed class DriverSqlLanguage(
    string[]? BraceEscapeKeywords = null, string[]? SchemaChangeRoutines = null, string[]? DynamicSqlRoutines = null,
    char? DateLiteralDelimiter = null)
{
    private static readonly IReadOnlyList<string> Keywords =
    [
        .. SqlDialect.CommonKeywords, "ASC", "ATTACH", "BEGIN", "CALL", "COMMIT", "DETACH", "ESCAPE", "EXCEPT",
        "EXEC", "EXECUTE", "FETCH", "FOR", "FULL", "INTERSECT", "LIMIT", "MERGE", "NATURAL", "OFFSET", "RENAME",
        "RETURNING", "ROLLBACK", "TABLE", "TOP", "TRUNCATE", "USING", "VIEW"
    ];

    private static readonly IReadOnlyList<string> Functions =
        ["ABS", "AVG", "CAST", "COALESCE", "COUNT", "LOWER", "MAX", "MIN", "NULLIF", "ROUND", "SUM", "UPPER"];
    private static readonly HashSet<string> KeywordNames = new(Keywords, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> FunctionNames = new(Functions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> SchemaCommands =
        new(["ALTER", "ATTACH", "CREATE", "DETACH", "DROP", "RENAME"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> CommandStarts =
        new(["ALTER", "BEGIN", "CALL", "COMMIT", "CREATE", "DELETE", "EXEC", "EXECUTE", "INSERT", "MERGE", "ROLLBACK",
            "SELECT", "UPDATE"], StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> EscapeNames = new(BraceEscapeKeywords ?? [], StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> SchemaRoutines = new(SchemaChangeRoutines ?? [], StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> DynamicRoutines = new(DynamicSqlRoutines ?? [], StringComparer.OrdinalIgnoreCase);

    internal SqlDialect CreateDialect() => new(Tokenize, Keywords, Functions,
        DriverIdentifierQuoting.Ansi.Quote, DriverIdentifierQuoting.Ansi.QualifiedName, null,
        MayChangeSchema, Format: SqlQueryFormatter.Create(Tokenize, new(Top: true, CanFormat: CanFormat)));

    private bool CanFormat(string Sql, SqlToken[] Tokens) =>
        !Sql.Contains('\\') || Tokenize(Sql, default, BackslashEscapes: true).AsSpan().SequenceEqual(Tokens);

    private SqlToken[] Tokenize(string Sql, CancellationToken Token) => Tokenize(Sql, Token, BackslashEscapes: false);

    private bool MayChangeSchema(string Sql)
    {
        var Commands = SchemaCommands.GetAlternateLookup<ReadOnlySpan<char>>();
        var Routines = SchemaRoutines.GetAlternateLookup<ReadOnlySpan<char>>();
        return Tokenize(Sql, default).Any(Token => Token.Kind is SqlTokenKind.Keyword or SqlTokenKind.Identifier &&
            (Commands.Contains(Sql.AsSpan(Token.Start, Token.Length)) || Routines.Contains(Sql.AsSpan(Token.Start, Token.Length))));
    }

    internal bool RequiresConfirmation(string Sql) =>
        RequiresConfirmation(Sql, Tokenize(Sql, default)) ||
        (Sql.Contains('\\') && RequiresConfirmation(Sql, Tokenize(Sql, default, BackslashEscapes: true)));

    private bool RequiresConfirmation(string Sql, SqlToken[] Tokens)
    {
        var Routines = DynamicRoutines.GetAlternateLookup<ReadOnlySpan<char>>();
        var Code = Tokens.Where(Token => Token.Kind != SqlTokenKind.Comment).ToArray();
        for (int Index = 0; Index < Code.Length; Index++)
        {
            var Token = Code[Index];
            var Text = Sql.AsSpan(Token.Start, Token.Length);
            if (SqlStatementLocator.IsWord(Sql, Token, "DROP") || SqlStatementLocator.IsWord(Sql, Token, "TRUNCATE") ||
                SqlStatementLocator.IsWord(Sql, Token, "CALL") ||
                (Token.Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier &&
                    Routines.Contains(Text.Trim("[]\"`"))) ||
                (SqlStatementLocator.IsWord(Sql, Token, "EXEC") || SqlStatementLocator.IsWord(Sql, Token, "EXECUTE")) &&
                    IsDynamicExecution(Sql, Code, Index + 1))
            {
                return true;
            }

            if (!SqlStatementLocator.IsWord(Sql, Token, "UPDATE") && !SqlStatementLocator.IsWord(Sql, Token, "DELETE"))
            {
                continue;
            }
            if (Index > 0 && (SqlStatementLocator.IsWord(Sql, Code[Index - 1], "ON") ||
                SqlStatementLocator.IsWord(Sql, Code[Index - 1], "FOR")))
            {
                continue;
            }

            if (!HasWhereClause(Sql, Code, Index + 1))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsDynamicExecution(string Sql, SqlToken[] Tokens, int Index)
    {
        if (Index + 1 < Tokens.Length && Tokens[Index].Kind == SqlTokenKind.Variable && IsSymbol(Sql, Tokens[Index + 1], '='))
        {
            Index += 2; // The procedure's return status may be assigned to a variable.
        }
        return Index >= Tokens.Length || Tokens[Index].Kind is SqlTokenKind.String or SqlTokenKind.Variable ||
            IsSymbol(Sql, Tokens[Index], '(') || SqlStatementLocator.IsWord(Sql, Tokens[Index], "IMMEDIATE");
    }

    private static bool HasWhereClause(string Sql, SqlToken[] Tokens, int Index)
    {
        // A later command or a nested query cannot provide this command's WHERE clause.
        var Commands = CommandStarts.GetAlternateLookup<ReadOnlySpan<char>>();
        int Depth = 0;
        for (; Index < Tokens.Length; Index++)
        {
            var Token = Tokens[Index];
            if (Token is { Kind: SqlTokenKind.Symbol, Length: 1 })
            {
                switch (Sql[Token.Start])
                {
                    case '(':
                        Depth++;
                        break;
                    case ')' when Depth == 0:
                    case ';' when Depth == 0:
                        return false;
                    case ')':
                        Depth--;
                        break;
                }
            }
            if (Depth == 0 && Token.Kind == SqlTokenKind.Keyword)
            {
                if (Commands.Contains(Sql.AsSpan(Token.Start, Token.Length)))
                {
                    return false;
                }
                if (SqlStatementLocator.IsWord(Sql, Token, "WHERE") && !IsSymbol(Sql, Tokens[Index - 1], '.'))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsSymbol(string Sql, SqlToken Token, char Value) =>
        Token is { Kind: SqlTokenKind.Symbol, Length: 1 } && Sql[Token.Start] == Value;

    private SqlToken[] Tokenize(string Sql, CancellationToken Token, bool BackslashEscapes)
    {
        var Result = new List<SqlToken>();
        var Keywords = KeywordNames.GetAlternateLookup<ReadOnlySpan<char>>();
        var Functions = FunctionNames.GetAlternateLookup<ReadOnlySpan<char>>();
        var Escapes = EscapeNames.GetAlternateLookup<ReadOnlySpan<char>>();
        bool AfterBrace = false;
        for (int End = 0; End < Sql.Length;)
        {
            Token.ThrowIfCancellationRequested();
            int Start = End++;
            char Character = Sql[Start];
            char Next = End < Sql.Length ? Sql[End] : '\0';
            var Kind = SqlTokenKind.Symbol;
            bool Complete = true;
            if (char.IsWhiteSpace(Character) || Character == '\uFEFF')
            {
                continue;
            }
            if (Character == '-' && Next == '-')
            {
                int LineEnd = Sql.AsSpan(End + 1).IndexOfAny('\r', '\n');
                End = LineEnd < 0 ? Sql.Length : End + 1 + LineEnd;
                Kind = SqlTokenKind.Comment;
            }
            else if (Character == '/' && Next == '*')
            {
                int Close = Sql.IndexOf("*/", End + 1, StringComparison.Ordinal);
                Complete = Close >= 0;
                End = Complete ? Close + 2 : Sql.Length;
                Kind = SqlTokenKind.Comment;
            }
            else if (Character is 'n' or 'N' && Next == '\'')
            {
                End++;
                Complete = ReadDelimited(Sql, ref End, '\'', BackslashEscapes);
                Kind = SqlTokenKind.String;
            }
            else if (Character is '\'' or '"' or '[' or '`')
            {
                char Delimiter = Character == '[' ? ']' : Character;
                Complete = ReadDelimited(Sql, ref End, Delimiter, BackslashEscapes && Character != '[');
                Kind = Character == '\'' ? SqlTokenKind.String : SqlTokenKind.QuotedIdentifier;
            }
            else if (Character == DateLiteralDelimiter && char.IsAsciiDigit(Next) && FindDateEnd(Sql, End, Character) is int Close)
            {
                End = Close + 1;
                Kind = SqlTokenKind.String;
            }
            else if (Character == '?' || (Character is '@' or ':' or '$' && IsIdentifierCharacter(Next)))
            {
                while (Character != '?' && End < Sql.Length && IsIdentifierCharacter(Sql[End]))
                {
                    End++;
                }
                Kind = SqlTokenKind.Variable;
            }
            else if (char.IsAsciiDigit(Character) || (Character == '.' && char.IsAsciiDigit(Next)))
            {
                End = ReadNumber(Sql, Start);
                Kind = SqlTokenKind.Number;
            }
            else if (IsIdentifierCharacter(Character))
            {
                while (End < Sql.Length && IsIdentifierCharacter(Sql[End]))
                {
                    End++;
                }
                var Word = Sql.AsSpan(Start, End - Start);
                Kind = Keywords.Contains(Word) || (AfterBrace && Escapes.Contains(Word)) ? SqlTokenKind.Keyword :
                    Functions.Contains(Word) && Sql.AsSpan(End).TrimStart() is ['(', ..] ? SqlTokenKind.Function : SqlTokenKind.Identifier;
            }

            Result.Add(new SqlToken(Start, End - Start, Kind, Complete));
            if (Kind != SqlTokenKind.Comment)
            {
                AfterBrace = Kind == SqlTokenKind.Symbol && Character == '{';
            }
        }
        return Result.ToArray();
    }

    private static bool IsIdentifierCharacter(char Character) => char.IsLetterOrDigit(Character) || Character is '_' or '#' or '$';

    private static int? FindDateEnd(string Sql, int Index, char Delimiter)
    {
        for (; Index < Sql.Length; Index++)
        {
            if (Sql[Index] == Delimiter)
            {
                return Index;
            }
            if (!char.IsAsciiDigit(Sql[Index]) && Sql[Index] is not ('-' or '/' or ':' or '.' or ' '))
            {
                break;
            }
        }
        return null;
    }

    private static bool ReadDelimited(string Sql, ref int End, char Delimiter, bool BackslashEscapes)
    {
        while (End < Sql.Length)
        {
            char Character = Sql[End++];
            if (BackslashEscapes && Character == '\\' && End < Sql.Length)
            {
                End++;
            }
            else if (Character == Delimiter)
            {
                if (End == Sql.Length || Sql[End] != Delimiter)
                {
                    return true;
                }
                End++;
            }
        }
        return false;
    }

    private static int ReadNumber(string Sql, int Start)
    {
        int End = ReadDigits(Sql, Start);
        if (End == Start + 1 && Sql[Start] == '0' && End + 1 < Sql.Length &&
            Sql[End] is 'x' or 'X' && char.IsAsciiHexDigit(Sql[End + 1]))
        {
            End++;
            while (End < Sql.Length && char.IsAsciiHexDigit(Sql[End]))
            {
                End++;
            }
            return End;
        }
        if (End < Sql.Length && Sql[End] == '.')
        {
            End = ReadDigits(Sql, End + 1);
        }
        if (End < Sql.Length && Sql[End] is 'e' or 'E')
        {
            int Exponent = End + 1;
            if (Exponent < Sql.Length && Sql[Exponent] is '+' or '-')
            {
                Exponent++;
            }
            int AfterExponent = ReadDigits(Sql, Exponent);
            if (AfterExponent > Exponent)
            {
                End = AfterExponent;
            }
        }
        return End;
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
