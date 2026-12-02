using System.Globalization;
using SqlWorkbay.Core;

namespace SqlWorkbay.Mdb;

internal sealed record MdbSelect(string Table, string? Alias, int? Top, IReadOnlyList<MdbProjection> Projection,
    IReadOnlyList<MdbPredicate> Where, IReadOnlyList<MdbSort> OrderBy)
{
    internal static MdbSelect Parse(string sql, CancellationToken token)
    {
        var tokens = MdbEditorLanguage.Tokenize(sql, token);
        if (tokens.Any(lexeme => lexeme is { Kind: SqlTokenKind.Comment, Complete: false }))
        {
            throw new InvalidDataException("The Access MDB statement contains an unclosed block comment.");
        }
        return new Parser(sql, tokens.Where(lexeme => lexeme.Kind != SqlTokenKind.Comment).ToArray()).Parse();
    }

    private sealed class Parser(string sql, SqlToken[] tokens)
    {
        private int _index;

        internal MdbSelect Parse()
        {
            Require("SELECT");
            int? top = null;
            if (Take("TOP"))
            {
                if (!int.TryParse(ReadToken(SqlTokenKind.Number), NumberStyles.None, CultureInfo.InvariantCulture,
                        out int limit) || limit <= 0)
                {
                    throw Error("TOP requires a positive whole number.");
                }
                top = limit;
            }

            var projection = new List<MdbProjection>();
            if (!Take("*"))
            {
                do
                {
                    var column = ReadColumn();
                    projection.Add(new MdbProjection(column, Take("AS") ? ReadName() : null));
                }
                while (Take(","));
            }

            Require("FROM");
            string table = ReadName();
            string? alias = Take("AS") || IsName ? ReadName() : null;

            var predicates = new List<MdbPredicate>();
            if (Take("WHERE"))
            {
                do
                {
                    var column = ReadColumn();
                    if (Take("IS"))
                    {
                        var op = Take("NOT") ? MdbComparison.IsNotNull : MdbComparison.IsNull;
                        Require("NULL");
                        predicates.Add(new MdbPredicate(column, op, null));
                    }
                    else
                    {
                        var op = ReadComparison();
                        object literal = op is MdbComparison.Like or MdbComparison.NotLike ? ReadLikePattern() : ReadLiteral();
                        predicates.Add(new MdbPredicate(column, op, literal));
                    }
                }
                while (Take("AND"));
            }

            var order = new List<MdbSort>();
            if (Take("ORDER"))
            {
                Require("BY");
                do
                {
                    var column = ReadColumn();
                    bool descending = Take("DESC");
                    if (!descending)
                    {
                        Take("ASC");
                    }
                    order.Add(new MdbSort(column, descending));
                }
                while (Take(","));
            }

            Take(";");
            if (_index < tokens.Length)
            {
                throw Error("Unexpected text after the SELECT statement.");
            }
            return new MdbSelect(table, alias, top, projection, predicates, order);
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
            if (!HasToken(SqlTokenKind.String) || sql[tokens[_index].Start] == '#')
            {
                throw Error("LIKE requires a quoted text pattern.");
            }
            string text = ReadToken(SqlTokenKind.String);
            return Unquote(text, text[0]);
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
                string text = ReadToken(SqlTokenKind.String);
                if (text[0] != '#')
                {
                    return Unquote(text, text[0]);
                }
                return DateTime.TryParse(text.AsSpan(1, text.Length - 2), CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces, out var date)
                    ? date : throw Error("Invalid Access date literal.");
            }

            bool negative = Take("-");
            if (!negative)
            {
                Take("+");
            }
            if (HasToken(SqlTokenKind.Number))
            {
                string number = (negative ? "-" : "") + ReadToken(SqlTokenKind.Number);
                return new MdbNumber(number);
            }
            throw Error("Expected a text, numeric, date, or Boolean literal.");
        }

        private MdbColumnReference ReadColumn()
        {
            string first = ReadName();
            return Take(".") ? new MdbColumnReference(ReadName(), first) : new MdbColumnReference(first, null);
        }

        private bool IsBareName => HasToken(SqlTokenKind.Identifier) ||
            HasToken(SqlTokenKind.Keyword) &&
            SqlStatementLocator.IsWord(sql, tokens[_index], "LIKE");

        private bool IsName => IsBareName || HasToken(SqlTokenKind.QuotedIdentifier);

        private string ReadName()
        {
            if (IsBareName)
            {
                return ReadToken(tokens[_index].Kind);
            }
            if (HasToken(SqlTokenKind.QuotedIdentifier))
            {
                return Unquote(ReadToken(SqlTokenKind.QuotedIdentifier), ']');
            }
            throw Error("Expected a table, column, or alias name.");
        }

        private static string Unquote(string text, char delimiter) =>
            text[1..^1].Replace(new string(delimiter, 2), delimiter.ToString(), StringComparison.Ordinal);

        private bool HasToken(SqlTokenKind kind) =>
            _index < tokens.Length && tokens[_index].Kind == kind && tokens[_index].Complete;

        private string ReadToken(SqlTokenKind kind)
        {
            if (!HasToken(kind))
            {
                throw Error($"Expected a {kind.ToString().ToLowerInvariant()}.");
            }
            var next = tokens[_index++];
            return sql.Substring(next.Start, next.Length);
        }

        private void Require(string value)
        {
            if (!Take(value))
            {
                throw Error($"Expected {value}.");
            }
        }

        private bool Take(string value)
        {
            if (_index >= tokens.Length || !tokens[_index].Complete ||
                !sql.AsSpan(tokens[_index].Start, tokens[_index].Length).Equals(value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            _index++;
            return true;
        }

        private bool TakePair(char first, char second)
        {
            if (_index + 1 >= tokens.Length || tokens[_index].Length != 1 || tokens[_index + 1].Length != 1 ||
                tokens[_index].End != tokens[_index + 1].Start ||
                sql[tokens[_index].Start] != first || sql[tokens[_index + 1].Start] != second)
            {
                return false;
            }
            _index += 2;
            return true;
        }

        private static NotSupportedException Error(string detail) =>
            new($"Access MDB supports a single read-only SELECT from one table. {detail}");
    }
}

internal sealed record MdbColumnReference(string Name, string? Qualifier);
internal sealed record MdbProjection(MdbColumnReference Column, string? Alias);
internal sealed record MdbPredicate(MdbColumnReference Column, MdbComparison Comparison, object? Literal);
internal sealed record MdbSort(MdbColumnReference Column, bool Descending);
internal sealed record MdbNumber(string Text);

internal enum MdbComparison { Equal, NotEqual, Less, AtMost, Greater, AtLeast, IsNull, IsNotNull, Like, NotLike }
