using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public static class SqlServerEditorLanguage
{
    public static IReadOnlyList<string> Keywords { get; } = Enum.GetValues<TSqlTokenType>()
        .Where(IsKeyword).Select(Type => Type.ToString().ToUpperInvariant()).Append("GO").ToArray();

    public static IReadOnlyList<string> Functions { get; } = Array.AsReadOnly(
    [
        "ABS", "AVG", "CAST", "COALESCE", "CONCAT", "CONVERT", "COUNT", "COUNT_BIG", "DATEADD", "DATEDIFF",
        "DATETRUNC", "DB_NAME", "FORMAT", "GETDATE", "GETUTCDATE", "IIF", "ISNULL", "JSON_QUERY", "JSON_VALUE",
        "LAG", "LEAD", "LEFT", "LEN", "LOWER", "LTRIM", "MAX", "MIN", "NEWID", "NULLIF", "OBJECT_ID", "REPLACE",
        "RIGHT", "ROUND", "ROW_NUMBER", "RTRIM", "STRING_AGG", "STRING_SPLIT", "SUBSTRING", "SUM", "SYSDATETIME",
        "SYSUTCDATETIME", "TRIM", "TRY_CAST", "TRY_CONVERT", "UPPER", "XACT_STATE"
    ]);

    private static readonly HashSet<string> FunctionNames = new(Functions, StringComparer.OrdinalIgnoreCase);

    public static SqlToken[] Tokenize(string Sql, CancellationToken Token = default)
    {
        Token.ThrowIfCancellationRequested();
        var Result = new List<SqlToken>();
        int Consumed = 0;
        foreach (var Lexeme in SqlServerLanguage.Tokenize(Sql))
        {
            Token.ThrowIfCancellationRequested();
            if (Lexeme.Text is not { Length: > 0 } Text)
            {
                continue;
            }
            Consumed = Math.Max(Consumed, Lexeme.Offset + Text.Length);
            if (Lexeme.TokenType == TSqlTokenType.WhiteSpace)
            {
                continue;
            }

            var Kind = Lexeme.TokenType switch
            {
                TSqlTokenType.Go => SqlTokenKind.BatchSeparator,
                TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment => SqlTokenKind.Comment,
                TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral => SqlTokenKind.String,
                TSqlTokenType.QuotedIdentifier or TSqlTokenType.AsciiStringOrQuotedIdentifier => SqlTokenKind.QuotedIdentifier,
                TSqlTokenType.Variable => SqlTokenKind.Variable,
                TSqlTokenType.Integer or TSqlTokenType.Numeric or TSqlTokenType.Real or TSqlTokenType.HexLiteral or
                    TSqlTokenType.Money => SqlTokenKind.Number,
                _ when FunctionNames.Contains(Text) && IsCall(Sql, Consumed) => SqlTokenKind.Function,
                _ when IsKeyword(Lexeme.TokenType) => SqlTokenKind.Keyword,
                TSqlTokenType.Identifier or TSqlTokenType.PseudoColumn or TSqlTokenType.Label => SqlTokenKind.Identifier,
                _ => SqlTokenKind.Symbol
            };
            Result.Add(new SqlToken(Lexeme.Offset, Text.Length, Kind,
                Lexeme.TokenType != TSqlTokenType.SingleLineComment));
        }

        while (Consumed < Sql.Length && char.IsWhiteSpace(Sql[Consumed]))
        {
            Consumed++;
        }
        if (Consumed < Sql.Length)
        {
            var Tail = Sql.AsSpan(Consumed);
            var Kind = Tail[0] is '[' or '"' ? SqlTokenKind.QuotedIdentifier :
                Tail[0] == '\'' || Tail.StartsWith("N'", StringComparison.OrdinalIgnoreCase) ? SqlTokenKind.String :
                Tail.StartsWith("/*", StringComparison.Ordinal) ? SqlTokenKind.Comment : SqlTokenKind.Identifier;
            Result.Add(new SqlToken(Consumed, Tail.Length, Kind, Complete: false));
        }
        return Result.ToArray();
    }

    private static bool IsKeyword(TSqlTokenType Type) => Type > TSqlTokenType.EndOfFile && Type < TSqlTokenType.Bang;

    private static bool IsCall(string Text, int Start)
    {
        var Rest = Text.AsSpan(Start).TrimStart();
        return Rest.Length > 0 && Rest[0] == '(';
    }
}
