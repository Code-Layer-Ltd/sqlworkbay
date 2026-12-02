using SqlWorkbay.Core;
using static SqlWorkbay.Core.SqlStatementLocator;

namespace SqlWorkbay.PostgreSql;

internal static class PostgreSqlStatementGuard
{
    private static readonly SqlStatementGuardRules Rules = new(
        CheckCteBodies: true, UnwrapCommand: ExplainedCommand, AfterCteBody: AfterCteBody);

    internal static bool RequiresConfirmation(string Sql, SqlToken[] Tokens) =>
        SqlStatementGuard.RequiresConfirmation(Sql, Tokens, Rules: Rules);

    private static ReadOnlySpan<SqlToken> ExplainedCommand(string Sql, ReadOnlySpan<SqlToken> Tokens)
    {
        if (!IsWord(Sql, Tokens, 0, "EXPLAIN"))
        {
            return Tokens;
        }
        if (IsAnalyze(Sql, Tokens, 1))
        {
            return Tokens[(IsWord(Sql, Tokens, 2, "VERBOSE") ? 3 : 2)..];
        }
        if (SymbolAt(Sql, Tokens, 1) == '(')
        {
            int Command = AfterParentheses(Sql, Tokens, 1);
            for (int Index = 2; Index < Command - 1; Index++)
            {
                if (IsAnalyze(Sql, Tokens, Index) && (Index == 2 || SymbolAt(Sql, Tokens, Index - 1) == ','))
                {
                    var Value = Sql.AsSpan(Tokens[Index + 1].Start, Tokens[Index + 1].Length).Trim('\'').Trim('"');
                    if (!Value.Equals("FALSE", StringComparison.OrdinalIgnoreCase) &&
                        !Value.Equals("OFF", StringComparison.OrdinalIgnoreCase) &&
                        !Value.Equals("NO", StringComparison.OrdinalIgnoreCase) && !Value.SequenceEqual("0"))
                    {
                        return Tokens[Command..];
                    }
                }
            }
        }
        return [];
    }

    private static bool IsAnalyze(string Sql, ReadOnlySpan<SqlToken> Tokens, int Index) =>
        IsWord(Sql, Tokens, Index, "ANALYZE") || IsWord(Sql, Tokens, Index, "ANALYSE");

    private static int AfterCteBody(string Sql, ReadOnlySpan<SqlToken> Tokens, int Index)
    {
        if (IsWord(Sql, Tokens, Index, "SEARCH"))
        {
            Index = AfterClauseName(Sql, Tokens, Index, "SET");
        }
        if (IsWord(Sql, Tokens, Index, "CYCLE"))
        {
            Index = AfterClauseName(Sql, Tokens, Index, "USING");
        }
        return Index;
    }

    private static int AfterClauseName(string Sql, ReadOnlySpan<SqlToken> Tokens, int Start, string Keyword)
    {
        for (int Index = Start + 1; Index < Tokens.Length - 1; Index++)
        {
            if (IsWord(Sql, Tokens, Index, Keyword))
            {
                return Index + 2;
            }
        }
        return Tokens.Length;
    }
}
