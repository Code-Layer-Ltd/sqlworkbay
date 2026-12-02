using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed record MySqlCompletionSource(string? Schema, string Table, string Alias, IReadOnlyList<string>? ProjectedColumns = null);

public sealed record MySqlCompletionContext(
    int Start, int Length, string Prefix, bool TablePosition, bool SchemaPosition, IReadOnlyList<string> Qualifiers,
    IReadOnlyList<MySqlCompletionSource> Sources, IReadOnlyList<MySqlCompletionSource> LocalTables);

public static partial class MySqlEditorLanguage
{
    public static MySqlCompletionContext? FindCompletionContext(string sql, int caret,
        IReadOnlyList<MySqlToken>? lexicalTokens = null, CancellationToken cancellationToken = default)
    {
        var tokens = ToSharedTokens(lexicalTokens ?? Tokenize(sql, cancellationToken));
        var context = SqlCompletionAnalyzer.FindCompletionContext(sql, caret, tokens, cancellationToken);
        return context is null ? null : new MySqlCompletionContext(context.Start, context.Length, context.Prefix,
            context.TablePosition, context.SchemaPosition, context.Qualifiers,
            context.Sources.Select(ToMySqlSource).ToArray(), context.LocalTables.Select(ToMySqlSource).ToArray());
    }

    public static SqlToken[] ToSharedTokens(IEnumerable<MySqlToken> tokens) =>
        tokens.Select(token => new SqlToken(token.Start, token.Length, (SqlTokenKind)token.Kind, token.Complete)).ToArray();

    private static MySqlCompletionSource ToMySqlSource(SqlCompletionSource source) =>
        new(source.Schema, source.Table, source.Alias, source.ProjectedColumns);

    public static bool MayChangeSchema(string sql)
    {
        if (!sql.Contains("CREATE", StringComparison.OrdinalIgnoreCase) && !sql.Contains("ALTER", StringComparison.OrdinalIgnoreCase) &&
            !sql.Contains("DROP", StringComparison.OrdinalIgnoreCase) && !sql.Contains("RENAME", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool start = true;
        foreach (var token in Tokenize(sql))
        {
            if (token.Kind == MySqlTokenKind.Comment)
            {
                if (sql.AsSpan(token.Start, token.Length).StartsWith("/*!"))
                {
                    return true;
                }
                continue;
            }
            if (start && (IsWord(sql, token, "CREATE") || IsWord(sql, token, "ALTER") ||
                IsWord(sql, token, "DROP") || IsWord(sql, token, "RENAME")))
            {
                return true;
            }
            start = IsSymbol(sql, token, ';');
        }
        return false;
    }

    private static bool IsWord(string sql, MySqlToken token, string word) =>
        token.Kind is MySqlTokenKind.Identifier or MySqlTokenKind.Keyword or MySqlTokenKind.Function &&
        sql.AsSpan(token.Start, token.Length).Equals(word, StringComparison.OrdinalIgnoreCase);

    private static bool IsSymbol(string sql, MySqlToken token, char symbol) =>
        token.Kind == MySqlTokenKind.Symbol && sql[token.Start] == symbol;
}
