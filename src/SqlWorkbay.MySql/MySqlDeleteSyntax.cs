using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.MySql;

internal static class MySqlDeleteSyntax
{
    internal static SqlAnalysis Analyze(string Sql, SqlToken[] Tokens)
    {
        int Index = Next(-1);
        while (Symbol(Index) == ';')
        {
            Index = Next(Index);
        }
        if (!Word(Index, "DELETE"))
        {
            return default;
        }
        Index = Next(Index);
        while (Word(Index, "LOW_PRIORITY") || Word(Index, "QUICK") || Word(Index, "IGNORE"))
        {
            Index = Next(Index);
        }
        if (!Word(Index, "FROM"))
        {
            return default;
        }

        int From = Index;
        Index = Next(Index);
        if (!IsName(Index))
        {
            return Invalid(Index < Tokens.Length ? Index : From, "Expected a table name after DELETE FROM.");
        }

        int Table = Index;
        string? Database = null;
        Index = Next(Index);
        if (Symbol(Index) == '.')
        {
            int AfterDot = Next(Index);
            if (Symbol(AfterDot) == '*')
            {
                return default;
            }
            if (!IsName(AfterDot))
            {
                return Invalid(AfterDot < Tokens.Length ? AfterDot : Index, "Expected a table name after the database qualifier.");
            }
            Database = Name(Table);
            Table = AfterDot;
            Index = Next(Table);
        }

        // Multi-table DELETE can name aliases before USING.
        if (IsMultiTable(Index))
        {
            return default;
        }
        if (!IsClauseOrEnd(Index))
        {
            bool HasAs = Word(Index, "AS");
            int Alias = HasAs ? Next(Index) : Index;
            if (!IsName(Alias) || IsClauseOrEnd(Alias) || Word(Alias, "AS"))
            {
                return HasAs
                    ? Invalid(Alias < Tokens.Length ? Alias : Index, "Expected a table alias after AS.")
                    : Unexpected(Index);
            }
            Index = Next(Alias);
        }
        if (IsMultiTable(Index))
        {
            return default;
        }
        return IsClauseOrEnd(Index) ? new(null, new SqlTableReference(Database, Name(Table), Span(Table))) : Unexpected(Index);

        bool IsMultiTable(int At) => Symbol(At) is ',' or '.' || Word(At, "USING");
        bool IsClauseOrEnd(int At) => At >= Tokens.Length || Symbol(At) == ';' ||
            Word(At, "WHERE") || Word(At, "ORDER") || Word(At, "LIMIT") ||
            Word(At, "PARTITION") || Word(At, "FOR") || Word(At, "RETURNING");
        bool IsName(int At) => At < Tokens.Length && Tokens[At].Complete && Tokens[At].Kind is
            SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier or SqlTokenKind.Keyword or SqlTokenKind.Function;
        string Name(int At) => SqlCompletionAnalyzer.ReadIdentifier(Sql, Tokens[At]);
        bool Word(int At, string Text) => SqlStatementLocator.IsWord(Sql, Tokens, At, Text);
        char Symbol(int At) => SqlStatementLocator.SymbolAt(Sql, Tokens, At);
        int Next(int At) => SqlStatementLocator.NextCodeToken(Tokens, At);
        SqlTextSpan Span(int At) => new(Tokens[At].Start, Tokens[At].Length);
        SqlAnalysis Invalid(int At, string Message) => new(new SqlDiagnostic(Span(At), Message));
        SqlAnalysis Unexpected(int At) => Invalid(At,
            "Unexpected text after the DELETE target. Expected a clause such as WHERE, ORDER BY, or LIMIT, or the end of the statement.");
    }
}
