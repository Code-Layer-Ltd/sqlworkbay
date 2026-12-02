using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public static class SqlServerEditorLanguage
{
    public static IReadOnlyList<string> Keywords { get; } = Enum.GetValues<TSqlTokenType>()
        .Where(IsKeyword).Select(type => type.ToString().ToUpperInvariant()).Append("GO").ToArray();

    public static IReadOnlyList<string> Functions { get; } = Array.AsReadOnly(new[]
    {
        "ABS", "AVG", "CAST", "COALESCE", "CONCAT", "CONVERT", "COUNT", "COUNT_BIG", "DATEADD", "DATEDIFF",
        "DATETRUNC", "DB_NAME", "FORMAT", "GETDATE", "GETUTCDATE", "IIF", "ISNULL", "JSON_QUERY", "JSON_VALUE",
        "LAG", "LEAD", "LEFT", "LEN", "LOWER", "LTRIM", "MAX", "MIN", "NEWID", "NULLIF", "OBJECT_ID", "REPLACE",
        "RIGHT", "ROUND", "ROW_NUMBER", "RTRIM", "STRING_AGG", "STRING_SPLIT", "SUBSTRING", "SUM", "SYSDATETIME",
        "SYSUTCDATETIME", "TRIM", "TRY_CAST", "TRY_CONVERT", "UPPER", "XACT_STATE"
    });

    private static readonly HashSet<string> FunctionNames = new(Functions, StringComparer.OrdinalIgnoreCase);

    public static SqlToken[] Tokenize(string sql, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var result = new List<SqlToken>();
        int consumed = 0;
        foreach (var lexeme in SqlServerLanguage.Tokenize(sql))
        {
            token.ThrowIfCancellationRequested();
            if (lexeme.Text is not { Length: > 0 } text)
            {
                continue;
            }
            consumed = Math.Max(consumed, lexeme.Offset + text.Length);
            if (lexeme.TokenType == TSqlTokenType.WhiteSpace)
            {
                continue;
            }

            var kind = lexeme.TokenType switch
            {
                TSqlTokenType.Go => SqlTokenKind.BatchSeparator,
                TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment => SqlTokenKind.Comment,
                TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral => SqlTokenKind.String,
                TSqlTokenType.QuotedIdentifier or TSqlTokenType.AsciiStringOrQuotedIdentifier => SqlTokenKind.QuotedIdentifier,
                TSqlTokenType.Variable => SqlTokenKind.Variable,
                TSqlTokenType.Integer or TSqlTokenType.Numeric or TSqlTokenType.Real or TSqlTokenType.HexLiteral or
                    TSqlTokenType.Money => SqlTokenKind.Number,
                _ when FunctionNames.Contains(text) && IsCall(sql, consumed) => SqlTokenKind.Function,
                _ when IsKeyword(lexeme.TokenType) => SqlTokenKind.Keyword,
                TSqlTokenType.Identifier or TSqlTokenType.PseudoColumn or TSqlTokenType.Label => SqlTokenKind.Identifier,
                _ => SqlTokenKind.Symbol
            };
            result.Add(new SqlToken(lexeme.Offset, text.Length, kind,
                lexeme.TokenType != TSqlTokenType.SingleLineComment));
        }

        while (consumed < sql.Length && char.IsWhiteSpace(sql[consumed]))
        {
            consumed++;
        }
        if (consumed < sql.Length)
        {
            var tail = sql.AsSpan(consumed);
            var kind = tail[0] is '[' or '"' ? SqlTokenKind.QuotedIdentifier :
                tail[0] == '\'' || tail.StartsWith("N'", StringComparison.OrdinalIgnoreCase) ? SqlTokenKind.String :
                tail.StartsWith("/*", StringComparison.Ordinal) ? SqlTokenKind.Comment : SqlTokenKind.Identifier;
            result.Add(new SqlToken(consumed, tail.Length, kind, Complete: false));
        }
        return result.ToArray();
    }

    private static bool IsKeyword(TSqlTokenType type) => type > TSqlTokenType.EndOfFile && type < TSqlTokenType.Bang;

    private static bool IsCall(string text, int start)
    {
        var rest = text.AsSpan(start).TrimStart();
        return rest.Length > 0 && rest[0] == '(';
    }
}
