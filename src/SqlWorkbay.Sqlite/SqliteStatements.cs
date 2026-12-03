using SQLitePCL;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.Sqlite;

public static class SqliteStatements
{
    internal static IReadOnlyList<string> Keywords { get; } =
    [
        .. SqlDialect.CommonKeywords, "ABORT", "ASC", "ATTACH", "BEGIN", "CHECK", "COLLATE", "COMMIT", "CONFLICT",
        "CONSTRAINT", "DEFAULT", "DETACH", "DO", "EXCEPT", "EXPLAIN", "FALSE", "FILTER", "FOREIGN", "FULL",
        "GENERATED", "GLOB", "INDEX", "INDEXED", "INTERSECT", "KEY", "LIMIT", "MATERIALIZED", "NATURAL", "OFFSET",
        "OVER", "PARTITION", "PLAN", "PRAGMA", "PRIMARY", "QUERY", "RECURSIVE", "REFERENCES", "REINDEX", "RELEASE",
        "RENAME", "REPLACE", "RETURNING", "ROLLBACK", "SAVEPOINT", "TABLE", "TEMP", "TRIGGER", "TRUE",
        "UNIQUE", "USING", "VACUUM", "VIEW", "VIRTUAL", "WINDOW"
    ];

    internal static IReadOnlyList<string> Functions { get; } =
    [
        "ABS", "AVG", "COALESCE", "COUNT", "DATE", "DATETIME", "IFNULL", "JSON", "JSON_EXTRACT", "LENGTH", "LOWER",
        "MAX", "MIN", "ROUND", "SQLITE_VERSION", "STRFTIME", "SUM", "TOTAL", "TYPEOF", "UPPER"
    ];

    private static readonly HashSet<string> KeywordNames = new(Keywords, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> FunctionNames = new(Functions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> SchemaCommands = new(["CREATE", "ALTER", "DROP", "ATTACH", "DETACH"], StringComparer.OrdinalIgnoreCase);

    public static string QuoteIdentifier(string Identifier) =>
        "\"" + Identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static string QualifiedName(DatabaseObject Item) => $"{QuoteIdentifier(Item.Schema)}.{QuoteIdentifier(Item.Name)}";

    public static bool RequiresConfirmation(string Sql) => SplitStatements(Sql, CancellationToken.None).Any(Range =>
    {
        string Statement = Sql[Range.Start..Range.End];
        return SqlStatementGuard.RequiresConfirmation(Statement, Tokenize(Statement), SingleStatement: true);
    });

    internal static string? BoundedPreviewSql(string Sql, int Limit) =>
        SqlSelectPreview.FindLimitPosition(Sql, Tokenize(Sql)) is { } Position
            ? Sql.Insert(Position, FormattableString.Invariant($" LIMIT {Limit}")) : null;

    internal static bool RollsBack(string Sql)
    {
        var First = Tokenize(Sql).FirstOrDefault(Token => Token.Kind != SqlTokenKind.Comment);
        return First.Kind == SqlTokenKind.Keyword &&
            Sql.AsSpan(First.Start, First.Length).Equals("ROLLBACK", StringComparison.OrdinalIgnoreCase);
    }

    public static SqlToken[] TokenizeForFormatting(string Sql, CancellationToken Token) => TokenizeSql(Sql, Token);

    internal static SqlToken[] TokenizeSql(string Sql, CancellationToken Token) => Tokenize(Sql, Token).ToArray();

    internal static bool MayChangeSchema(string Sql)
    {
        var Commands = SchemaCommands.GetAlternateLookup<ReadOnlySpan<char>>();
        return Tokenize(Sql).Any(Token => Token.Kind == SqlTokenKind.Keyword && Commands.Contains(Sql.AsSpan(Token.Start, Token.Length)));
    }

    private static IEnumerable<SqlToken> Tokenize(string Sql, CancellationToken Token = default)
    {
        var Keywords = KeywordNames.GetAlternateLookup<ReadOnlySpan<char>>();
        var Functions = FunctionNames.GetAlternateLookup<ReadOnlySpan<char>>();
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
                int LineEnd = Sql.IndexOf('\n', End + 1);
                End = LineEnd < 0 ? Sql.Length : LineEnd;
                Kind = SqlTokenKind.Comment;
            }
            else if (Character == '/' && Next == '*')
            {
                int Close = Sql.IndexOf("*/", End + 1, StringComparison.Ordinal);
                Complete = Close >= 0;
                End = Close < 0 ? Sql.Length : Close + 2;
                Kind = SqlTokenKind.Comment;
            }
            else if (Character is '\'' or '"' or '[' or '`')
            {
                char Delimiter = Character == '[' ? ']' : Character;
                Complete = false;
                while (End < Sql.Length)
                {
                    if (Sql[End++] == Delimiter)
                    {
                        if (Delimiter == ']' || End == Sql.Length || Sql[End] != Delimiter)
                        {
                            Complete = true;
                            break;
                        }
                        End++;
                    }
                }
                Kind = Character == '\'' ? SqlTokenKind.String : SqlTokenKind.QuotedIdentifier;
            }
            else if (Character is '@' or ':' or '$' or '?')
            {
                Kind = SqlTokenKind.Variable;
                if (Character == '?')
                {
                    while (End < Sql.Length && char.IsAsciiDigit(Sql[End]))
                    {
                        End++;
                    }
                }
                else
                {
                    while (End < Sql.Length)
                    {
                        if (IsIdentifierCharacter(Sql[End]))
                        {
                            End++;
                        }
                        else if (End + 1 < Sql.Length && Sql[End] == ':' && Sql[End + 1] == ':')
                        {
                            End += 2;
                        }
                        else
                        {
                            break;
                        }
                    }
                    if (End > Start + 1 && End < Sql.Length && Sql[End] == '(')
                    {
                        while (++End < Sql.Length && Sql[End] != ')' && !char.IsWhiteSpace(Sql[End]))
                        {
                        }
                        Complete = End < Sql.Length && Sql[End] == ')';
                        if (Complete)
                        {
                            End++;
                        }
                    }
                }
            }
            else if ((Character is 'x' or 'X') && Next == '\'')
            {
                int Close = Sql.IndexOf('\'', End + 1);
                Complete = Close >= 0;
                End = Complete ? Close + 1 : Sql.Length;
                Kind = SqlTokenKind.String;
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
                Kind = Keywords.Contains(Word) ? SqlTokenKind.Keyword :
                    Functions.Contains(Word) && Sql.AsSpan(End).TrimStart() is ['(', ..] ? SqlTokenKind.Function : SqlTokenKind.Identifier;
            }
            yield return new SqlToken(Start, End - Start, Kind, Complete);
        }
    }

    private static bool IsIdentifierCharacter(char Character) =>
        char.IsAsciiLetterOrDigit(Character) || Character is '_' or '$' || Character >= '\u0080';

    private static int ReadNumber(string Sql, int Start)
    {
        if (Start + 2 < Sql.Length && Sql[Start] == '0' && Sql[Start + 1] is 'x' or 'X' && char.IsAsciiHexDigit(Sql[Start + 2]))
        {
            return ReadDigits(Sql, Start + 2, Hex: true);
        }

        int End = ReadDigits(Sql, Start);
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

    private static int ReadDigits(string Sql, int Index, bool Hex = false)
    {
        while (Index < Sql.Length && IsDigit(Sql[Index]))
        {
            Index++;
            if (Index + 1 < Sql.Length && Sql[Index] == '_' && IsDigit(Sql[Index + 1]))
            {
                Index++;
            }
        }
        return Index;

        bool IsDigit(char Character) => Hex ? char.IsAsciiHexDigit(Character) : char.IsAsciiDigit(Character);
    }

    public static SqlTextSpan? FindCurrentStatement(string Sql, int Caret, CancellationToken Token)
    {
        SqlTextSpan? Match = null;
        foreach (var (Span, Terminated) in SplitStatementSpans(Sql, Token))
        {
            int FirstCodeValue = FirstCode(Sql, Span);
            if (FirstCodeValue > Caret)
            {
                return Match;
            }
            if (FirstCodeValue >= Span.End || Caret > Span.End)
            {
                continue;
            }

            var Statement = Sql.AsSpan(Span.Start, Span.Length).Trim();
            if (!Terminated && raw.sqlite3_complete(string.Concat(Statement, "\n;")) == 0)
            {
                return null;
            }

            int Start = Span.Start;
            int End = Span.End;
            while (char.IsWhiteSpace(Sql[Start]))
            {
                Start++;
            }
            while (char.IsWhiteSpace(Sql[End - 1]))
            {
                End--;
            }
            if (Caret <= End)
            {
                Match = new SqlTextSpan(Start, End - Start);
            }
        }
        return Match;
    }

    internal static IEnumerable<SqlTextSpan> SplitStatements(string Sql, CancellationToken Token) =>
        SplitStatementSpans(Sql, Token).Select(Item => Item.Span);

    private static IEnumerable<(SqlTextSpan Span, bool Terminated)> SplitStatementSpans(string Sql, CancellationToken Token)
    {
        if (Sql.Contains('\0'))
        {
            throw new InvalidOperationException("SQLite SQL cannot contain a null character.");
        }

        // Microsoft.Data.Sqlite executes pending statements when disposing a reader.
        // Submit individual statements so cancellation can stop before the rest of the batch.
        int Start = 0;
        for (int End = Sql.IndexOf(';'); End >= 0; End = Sql.IndexOf(';', End + 1))
        {
            Token.ThrowIfCancellationRequested();
            string Candidate = Sql[Start..(End + 1)];
            if (raw.sqlite3_complete(Candidate) != 0)
            {
                yield return (new SqlTextSpan(Start, End + 1 - Start), true);
                Start = End + 1;
            }
        }

        if (!Sql.AsSpan(Start).IsWhiteSpace())
        {
            yield return (new SqlTextSpan(Start, Sql.Length - Start), false);
        }
    }

    private static int FirstCode(string Sql, SqlTextSpan Span)
    {
        int Index = Span.Start;
        while (Index < Span.End)
        {
            if (char.IsWhiteSpace(Sql[Index]) || Sql[Index] == ';')
            {
                Index++;
                continue;
            }
            var Rest = Sql.AsSpan(Index, Span.End - Index);
            if (Rest.StartsWith("--", StringComparison.Ordinal))
            {
                int Next = Rest.IndexOfAny('\r', '\n');
                Index = Next < 0 ? Span.End : Index + Next;
            }
            else if (Rest.StartsWith("/*", StringComparison.Ordinal))
            {
                int Next = Rest[2..].IndexOf("*/", StringComparison.Ordinal);
                Index = Next < 0 ? Span.End : Index + Next + 4;
            }
            else
            {
                break;
            }
        }
        return Index;
    }
}
