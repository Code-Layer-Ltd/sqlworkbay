using SQLitePCL;
using SqlWorkbay.Core;

namespace SqlWorkbay.Sqlite;

public static class SqliteStatements
{
    public static string QuoteIdentifier(string Identifier) =>
        "\"" + Identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static string QualifiedName(DatabaseObject Item) => $"{QuoteIdentifier(Item.Schema)}.{QuoteIdentifier(Item.Name)}";

    public static bool RequiresConfirmation(string Sql) => SplitStatements(Sql, CancellationToken.None).Any(Statement =>
        SqlStatementGuard.RequiresConfirmation(Statement, Tokenize(Statement), SingleStatement: true));

    public static SqlToken[] TokenizeForFormatting(string Sql, CancellationToken Token) => Tokenize(Sql, Token).ToArray();

    private static IEnumerable<SqlToken> Tokenize(string Sql, CancellationToken Token = default)
    {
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
            else if (IsIdentifierCharacter(Character))
            {
                while (End < Sql.Length && IsIdentifierCharacter(Sql[End]))
                {
                    End++;
                }
                Kind = SqlTokenKind.Identifier;
            }
            yield return new SqlToken(Start, End - Start, Kind, Complete);
        }
    }

    private static bool IsIdentifierCharacter(char Character) =>
        char.IsAsciiLetterOrDigit(Character) || Character is '_' or '$' || Character >= '\u0080';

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

    internal static IEnumerable<string> SplitStatements(string Sql, CancellationToken Token) =>
        SplitStatementSpans(Sql, Token).Select(Item => Sql[Item.Span.Start..Item.Span.End]);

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
