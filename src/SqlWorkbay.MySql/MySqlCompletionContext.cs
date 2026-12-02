using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed record MySqlCompletionSource(string? Schema, string Table, string Alias, IReadOnlyList<string>? ProjectedColumns = null);

public sealed record MySqlCompletionContext(
    int Start, int Length, string Prefix, bool TablePosition, bool SchemaPosition, IReadOnlyList<string> Qualifiers,
    IReadOnlyList<MySqlCompletionSource> Sources, IReadOnlyList<MySqlCompletionSource> LocalTables);

public static partial class MySqlEditorLanguage
{
    internal const string AdditionalJoinKeyword = "STRAIGHT_JOIN";

    public static MySqlCompletionContext? FindCompletionContext(string Sql, int Caret,
        IReadOnlyList<MySqlToken>? LexicalTokens = null, CancellationToken Token = default)
    {
        var Tokens = ToSharedTokens(LexicalTokens ?? Tokenize(Sql, Token));
        var Context = SqlCompletionAnalyzer.FindCompletionContext(Sql, Caret, Tokens, Token, AdditionalJoinKeyword: AdditionalJoinKeyword);
        return Context is null ? null : new MySqlCompletionContext(Context.Start, Context.Length, Context.Prefix,
            Context.TablePosition, Context.SchemaPosition, Context.Qualifiers,
            Context.Sources.Select(ToMySqlSource).ToArray(), Context.LocalTables.Select(ToMySqlSource).ToArray());
    }

    public static SqlToken[] ToSharedTokens(IEnumerable<MySqlToken> Tokens) =>
        Tokens.Select(Token => new SqlToken(Token.Start, Token.Length, (SqlTokenKind)Token.Kind, Token.Complete)).ToArray();

    private static MySqlCompletionSource ToMySqlSource(SqlCompletionSource Source) =>
        new(Source.Schema, Source.Table, Source.Alias, Source.ProjectedColumns);

    public static bool MayChangeSchema(string Sql)
    {
        if (!Sql.Contains("CREATE", StringComparison.OrdinalIgnoreCase) && !Sql.Contains("ALTER", StringComparison.OrdinalIgnoreCase) &&
            !Sql.Contains("DROP", StringComparison.OrdinalIgnoreCase) && !Sql.Contains("RENAME", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool Start = true;
        foreach (var Token in Tokenize(Sql))
        {
            if (Token.Kind == MySqlTokenKind.Comment)
            {
                if (Sql.AsSpan(Token.Start, Token.Length).StartsWith("/*!"))
                {
                    return true;
                }
                continue;
            }
            if (Start && (IsWord(Sql, Token, "CREATE") || IsWord(Sql, Token, "ALTER") ||
                IsWord(Sql, Token, "DROP") || IsWord(Sql, Token, "RENAME")))
            {
                return true;
            }
            Start = IsSymbol(Sql, Token, ';');
        }
        return false;
    }

    private static bool IsWord(string Sql, MySqlToken Token, string Word) =>
        Token.Kind is MySqlTokenKind.Identifier or MySqlTokenKind.Keyword or MySqlTokenKind.Function &&
        Sql.AsSpan(Token.Start, Token.Length).Equals(Word, StringComparison.OrdinalIgnoreCase);

    private static bool IsSymbol(string Sql, MySqlToken Token, char Symbol) =>
        Token.Kind == MySqlTokenKind.Symbol && Sql[Token.Start] == Symbol;
}
