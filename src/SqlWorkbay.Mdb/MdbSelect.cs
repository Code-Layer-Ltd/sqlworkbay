using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.Mdb;

internal sealed record MdbSelect(string Table, string? Alias, int? Top, IReadOnlyList<MdbProjection> Projection,
    IReadOnlyList<MdbPredicate> Where, IReadOnlyList<MdbSort> OrderBy)
{
    internal static MdbSelect Parse(string Sql, CancellationToken Token)
    {
        var Tokens = MdbEditorLanguage.Tokenize(Sql, Token);
        if (Tokens.Any(Lexeme => Lexeme is { Kind: SqlTokenKind.Comment, Complete: false }))
        {
            throw new InvalidDataException("The Access MDB statement contains an unclosed block comment.");
        }
        return new Parser(Sql, Tokens.Where(Lexeme => Lexeme.Kind != SqlTokenKind.Comment).ToArray()).Parse();
    }

    private sealed class Parser(string Sql, SqlToken[] Tokens)
    {
        private int Index;

        internal MdbSelect Parse()
        {
            Require("SELECT");
            int? Top = null;
            if (Take("TOP"))
            {
                if (!int.TryParse(ReadToken(SqlTokenKind.Number), NumberStyles.None, CultureInfo.InvariantCulture,
                        out int Limit) || Limit <= 0)
                {
                    throw Error("TOP requires a positive whole number.");
                }
                Top = Limit;
            }

            var Projection = new List<MdbProjection>();
            if (!Take("*"))
            {
                do
                {
                    var Column = ReadColumn();
                    Projection.Add(new MdbProjection(Column, Take("AS") ? ReadName() : null));
                }
                while (Take(","));
            }

            Require("FROM");
            string Table = ReadName();
            string? Alias = Take("AS") || IsName ? ReadName() : null;

            var Predicates = new List<MdbPredicate>();
            if (Take("WHERE"))
            {
                do
                {
                    var Column = ReadColumn();
                    if (Take("IS"))
                    {
                        var Op = Take("NOT") ? MdbComparison.IsNotNull : MdbComparison.IsNull;
                        Require("NULL");
                        Predicates.Add(new MdbPredicate(Column, Op, null));
                    }
                    else
                    {
                        var Op = ReadComparison();
                        object Literal = Op is MdbComparison.Like or MdbComparison.NotLike ? ReadLikePattern() : ReadLiteral();
                        Predicates.Add(new MdbPredicate(Column, Op, Literal));
                    }
                }
                while (Take("AND"));
            }

            var Order = new List<MdbSort>();
            if (Take("ORDER"))
            {
                Require("BY");
                do
                {
                    var Column = ReadColumn();
                    bool Descending = Take("DESC");
                    if (!Descending)
                    {
                        Take("ASC");
                    }
                    Order.Add(new MdbSort(Column, Descending));
                }
                while (Take(","));
            }

            Take(";");
            if (Index < Tokens.Length)
            {
                throw Error("Unexpected text after the SELECT statement.");
            }
            return new MdbSelect(Table, Alias, Top, Projection, Predicates, Order);
        }

        private MdbComparison ReadComparison()
        {
            if (Take("LIKE"))
            {
                return MdbComparison.Like;
            }
            if (Take("NOT"))
            {
                Require("LIKE");
                return MdbComparison.NotLike;
            }

            // A multi-character operator must be adjacent in the source.
            if (TakePair('<', '>') || TakePair('!', '='))
            {
                return MdbComparison.NotEqual;
            }
            if (TakePair('<', '='))
            {
                return MdbComparison.AtMost;
            }
            if (TakePair('>', '='))
            {
                return MdbComparison.AtLeast;
            }
            if (Take("="))
            {
                return MdbComparison.Equal;
            }
            if (Take("<"))
            {
                return MdbComparison.Less;
            }
            if (Take(">"))
            {
                return MdbComparison.Greater;
            }
            throw Error("Expected =, <>, !=, <, <=, >, >=, LIKE, NOT LIKE, IS NULL, or IS NOT NULL.");
        }

        private string ReadLikePattern()
        {
            if (!HasToken(SqlTokenKind.String) || Sql[Tokens[Index].Start] == '#')
            {
                throw Error("LIKE requires a quoted text pattern.");
            }
            string Text = ReadToken(SqlTokenKind.String);
            return Unquote(Text, Text[0]);
        }

        private object ReadLiteral()
        {
            if (Take("TRUE"))
            {
                return true;
            }
            if (Take("FALSE"))
            {
                return false;
            }

            if (HasToken(SqlTokenKind.String))
            {
                string Text = ReadToken(SqlTokenKind.String);
                if (Text[0] != '#')
                {
                    return Unquote(Text, Text[0]);
                }
                return DateTime.TryParse(Text.AsSpan(1, Text.Length - 2), CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces, out var Date)
                    ? Date : throw Error("Invalid Access date literal.");
            }

            bool Negative = Take("-");
            if (!Negative)
            {
                Take("+");
            }
            if (HasToken(SqlTokenKind.Number))
            {
                string Number = (Negative ? "-" : "") + ReadToken(SqlTokenKind.Number);
                return new MdbNumber(Number);
            }
            throw Error("Expected a text, numeric, date, or Boolean literal.");
        }

        private MdbColumnReference ReadColumn()
        {
            string First = ReadName();
            return Take(".") ? new MdbColumnReference(ReadName(), First) : new MdbColumnReference(First, null);
        }

        private bool IsBareName => HasToken(SqlTokenKind.Identifier) ||
            (HasToken(SqlTokenKind.Keyword) &&
            SqlStatementLocator.IsWord(Sql, Tokens[Index], "LIKE"));

        private bool IsName => IsBareName || HasToken(SqlTokenKind.QuotedIdentifier);

        private string ReadName()
        {
            if (IsBareName)
            {
                return ReadToken(Tokens[Index].Kind);
            }
            if (HasToken(SqlTokenKind.QuotedIdentifier))
            {
                return Unquote(ReadToken(SqlTokenKind.QuotedIdentifier), ']');
            }
            throw Error("Expected a table, column, or alias name.");
        }

        private static string Unquote(string Text, char Delimiter) =>
            Text[1..^1].Replace(new string(Delimiter, 2), Delimiter.ToString(), StringComparison.Ordinal);

        private bool HasToken(SqlTokenKind Kind) =>
            Index < Tokens.Length && Tokens[Index].Kind == Kind && Tokens[Index].Complete;

        private string ReadToken(SqlTokenKind Kind)
        {
            if (!HasToken(Kind))
            {
                throw Error($"Expected a {Kind.ToString().ToLowerInvariant()}.");
            }
            var Next = Tokens[Index++];
            return Sql.Substring(Next.Start, Next.Length);
        }

        private void Require(string Value)
        {
            if (!Take(Value))
            {
                throw Error($"Expected {Value}.");
            }
        }

        private bool Take(string Value)
        {
            if (Index >= Tokens.Length || !Tokens[Index].Complete ||
                !Sql.AsSpan(Tokens[Index].Start, Tokens[Index].Length).Equals(Value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            Index++;
            return true;
        }

        private bool TakePair(char First, char Second)
        {
            if (Index + 1 >= Tokens.Length || Tokens[Index].Length != 1 || Tokens[Index + 1].Length != 1 ||
                Tokens[Index].End != Tokens[Index + 1].Start ||
                Sql[Tokens[Index].Start] != First || Sql[Tokens[Index + 1].Start] != Second)
            {
                return false;
            }
            Index += 2;
            return true;
        }

        private static NotSupportedException Error(string Detail) =>
            new($"Access MDB supports a single read-only SELECT from one table. {Detail}");
    }
}

internal sealed record MdbColumnReference(string Name, string? Qualifier);
internal sealed record MdbProjection(MdbColumnReference Column, string? Alias);
internal sealed record MdbPredicate(MdbColumnReference Column, MdbComparison Comparison, object? Literal);
internal sealed record MdbSort(MdbColumnReference Column, bool Descending);
internal sealed record MdbNumber(string Text);

internal enum MdbComparison { Equal, NotEqual, Less, AtMost, Greater, AtLeast, IsNull, IsNotNull, Like, NotLike }
