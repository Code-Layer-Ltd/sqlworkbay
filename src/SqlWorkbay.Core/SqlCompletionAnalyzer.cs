namespace SqlWorkbay.Core;

public enum SqlTokenKind
{
    Identifier, Keyword, Function, QuotedIdentifier, String, Number, Comment, Variable, Symbol, BatchSeparator
}

public readonly record struct SqlToken(int Start, int Length, SqlTokenKind Kind, bool Complete = true)
{
    public int End => Start + Length;
}

public sealed record SqlCompletionSource(string? Schema, string Table, string Alias, IReadOnlyList<string>? ProjectedColumns = null, string? Database = null);

public sealed record SqlCompletionContext(
    int Start, int Length, string Prefix, bool TablePosition, bool SchemaPosition, IReadOnlyList<string> Qualifiers,
    IReadOnlyList<SqlCompletionSource> Sources, IReadOnlyList<SqlCompletionSource> LocalTables)
{
    public bool StartsPredicate { get; init; }
}

public static class SqlCompletionAnalyzer
{
    public static SqlCompletionContext? FindCompletionContext(string Sql, int Caret,
        IReadOnlyList<SqlToken> LexicalTokens, CancellationToken CancellationTokenArgument = default, bool SupportsDatabaseQualifier = false,
        string? AdditionalJoinKeyword = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(Caret);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Caret, Sql.Length);
        var Tokens = new List<SqlToken>();
        foreach (var Token in LexicalTokens)
        {
            if (Token.Kind is SqlTokenKind.String or SqlTokenKind.Comment &&
                Token.Start < Caret && (Caret < Token.End || (Caret == Token.End && !Token.Complete)))
            {
                return null;
            }
            if (IsSymbol(Sql, Token, ';') || Token.Kind == SqlTokenKind.BatchSeparator)
            {
                if (Token.Start >= Caret)
                {
                    break;
                }
                Tokens.Clear();
            }
            else if (Token.Kind != SqlTokenKind.Comment)
            {
                Tokens.Add(Token);
            }
        }

        int Word = Tokens.FindIndex(Token => Token.Start <= Caret && Caret <= Token.End &&
            (IsName(Token) || Token.Kind == SqlTokenKind.Variable));
        int Start = Word < 0 ? Caret : Tokens[Word].Start;
        int Length = Word < 0 ? 0 : Tokens[Word].Length;
        string Prefix = Word < 0 ? "" : ReadIdentifier(Sql, Tokens[Word], Caret);
        int Previous = Word >= 0 ? Word - 1 : Tokens.FindLastIndex(Token => Token.End <= Start);
        var Qualifiers = new List<string>(2);
        while (Previous >= 1 && IsSymbol(Sql, Tokens[Previous], '.') && IsName(Tokens[Previous - 1]))
        {
            Qualifiers.Insert(0, ReadIdentifier(Sql, Tokens[Previous - 1]));
            Previous -= 2;
        }
        if (Qualifiers.Count > (SupportsDatabaseQualifier ? 3 : 2))
        {
            return null;
        }

        CancellationTokenArgument.ThrowIfCancellationRequested();
        var Parentheses = MatchParentheses(Sql, Tokens);
        var Scopes = FindScopes(Sql, Caret, Tokens, Parentheses);
        var LocalTables = new Dictionary<string, SqlCompletionSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var Scope in Scopes)
        {
            ReadCtes(Sql, Tokens, Parentheses, Scope, LocalTables);
        }

        var Sources = new List<SqlCompletionSource>();
        var Aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var Scope in Scopes.AsEnumerable().Reverse())
        {
            foreach (var Source in ReadSources(Sql, Tokens, Parentheses, Scope, LocalTables, SupportsDatabaseQualifier, AdditionalJoinKeyword))
            {
                if (Aliases.Add(Source.Alias))
                {
                    Sources.Add(Source);
                }
            }
        }

        bool Table = Previous >= 0 && (ExpectsTable(Sql, Tokens[Previous], AdditionalJoinKeyword) ||
            (IsSymbol(Sql, Tokens[Previous], ',') && IsFromList(Sql, Tokens, Parentheses, Scopes[^1], Previous)));
        bool Schema = Previous >= 0 && IsWord(Sql, Tokens[Previous], "USE");
        return new SqlCompletionContext(Start, Length, Prefix, Table, Schema, Qualifiers, Sources, LocalTables.Values.ToArray())
        {
            StartsPredicate = Word < 0 && Sources.Count > 0 && Previous >= 0 &&
                (IsWord(Sql, Tokens[Previous], "WHERE") || IsWord(Sql, Tokens[Previous], "ON") || IsWord(Sql, Tokens[Previous], "HAVING"))
        };
    }

    private static Dictionary<int, int> MatchParentheses(string Sql, List<SqlToken> Tokens)
    {
        var Result = new Dictionary<int, int>();
        var Opens = new Stack<int>();
        for (int I = 0; I < Tokens.Count; I++)
        {
            if (IsSymbol(Sql, Tokens[I], '('))
            {
                Opens.Push(I);
            }
            else if (IsSymbol(Sql, Tokens[I], ')') && Opens.TryPop(out int Open))
            {
                Result.Add(Open, I);
            }
        }
        foreach (int Open in Opens)
        {
            Result.Add(Open, Tokens.Count);
        }
        return Result;
    }

    private static List<QueryScope> FindScopes(string Sql, int Caret, List<SqlToken> Tokens, Dictionary<int, int> Parentheses)
    {
        var Scopes = new List<QueryScope> { new(0, Tokens.Count) };
        foreach (var (Open, Close) in Parentheses.OrderBy(Pair => Pair.Key))
        {
            if (Open + 1 < Close && Tokens[Open].End <= Caret && (Close == Tokens.Count || Caret <= Tokens[Close].Start) &&
                (IsWord(Sql, Tokens[Open + 1], "SELECT") || IsWord(Sql, Tokens[Open + 1], "WITH")))
            {
                Scopes.Add(new QueryScope(Open + 1, Close));
            }
        }
        return Scopes;
    }

    private static void ReadCtes(string Sql, List<SqlToken> Tokens, Dictionary<int, int> Parentheses,
        QueryScope Scope, Dictionary<string, SqlCompletionSource> Locals)
    {
        int Index = Scope.Start;
        if (Index >= Scope.End || !IsWord(Sql, Tokens[Index++], "WITH"))
        {
            return;
        }
        if (Index < Scope.End && IsWord(Sql, Tokens[Index], "RECURSIVE"))
        {
            Index++;
        }

        while (Index < Scope.End && IsName(Tokens[Index]))
        {
            string Name = ReadIdentifier(Sql, Tokens[Index++]);
            IReadOnlyList<string>? Columns = null;
            if (Index < Scope.End && Parentheses.TryGetValue(Index, out int EndColumns))
            {
                Columns = Tokens.Skip(Index + 1).Take(EndColumns - Index - 1).Where(IsName)
                    .Select(Token => ReadIdentifier(Sql, Token)).ToArray();
                Index = EndColumns + 1;
            }
            if (Index + 1 >= Scope.End || !IsWord(Sql, Tokens[Index], "AS") ||
                !Parentheses.TryGetValue(Index + 1, out int EndQuery))
            {
                break;
            }
            Columns ??= ReadProjection(Sql, Tokens, Parentheses, Index + 2, EndQuery);
            Locals[Name] = new SqlCompletionSource(null, Name, Name, Columns);
            Index = EndQuery + 1;
            if (Index >= Scope.End || !IsSymbol(Sql, Tokens[Index++], ','))
            {
                break;
            }
        }
    }

    private static IEnumerable<SqlCompletionSource> ReadSources(string Sql, List<SqlToken> Tokens, Dictionary<int, int> Parentheses,
        QueryScope Scope, Dictionary<string, SqlCompletionSource> Locals, bool SupportsDatabaseQualifier, string? AdditionalJoinKeyword)
    {
        bool FromList = false;
        for (int Index = Scope.Start; Index < Scope.End; Index++)
        {
            var Token = Tokens[Index];
            bool From = IsWord(Sql, Token, "FROM");
            bool Join = IsJoin(Sql, Token, AdditionalJoinKeyword);
            bool Dml = (Index == Scope.Start && IsWord(Sql, Token, "UPDATE")) ||
                (IsWord(Sql, Token, "INTO") && (IsWord(Sql, Tokens[Scope.Start], "INSERT") || IsWord(Sql, Tokens[Scope.Start], "REPLACE")));
            if ((From || Join || Dml || (FromList && IsSymbol(Sql, Token, ','))) &&
                TryReadSource(Sql, Tokens, Parentheses, Index + 1, Scope.End, Locals, SupportsDatabaseQualifier, AdditionalJoinKeyword) is { } Source)
            {
                yield return Source;
            }
            if (From || Join || EndsFromList(Sql, Token))
            {
                FromList = From;
            }
            if (Parentheses.TryGetValue(Index, out int End))
            {
                Index = End;
            }
        }
    }

    private static SqlCompletionSource? TryReadSource(string Sql, List<SqlToken> Tokens, Dictionary<int, int> Parentheses,
        int Index, int End, Dictionary<string, SqlCompletionSource> Locals, bool SupportsDatabaseQualifier, string? AdditionalJoinKeyword)
    {
        if (Index >= End)
        {
            return null;
        }
        if (Parentheses.TryGetValue(Index, out int InnerEnd))
        {
            string? DerivedAlias = ReadAlias(Sql, Tokens, InnerEnd + 1, End);
            return DerivedAlias is null ? null : new SqlCompletionSource(null, DerivedAlias, DerivedAlias,
                ReadProjection(Sql, Tokens, Parentheses, Index + 1, InnerEnd));
        }
        if (!IsName(Tokens[Index]) || ExpectsTable(Sql, Tokens[Index], AdditionalJoinKeyword) || EndsFromList(Sql, Tokens[Index]))
        {
            return null;
        }

        string Name = ReadIdentifier(Sql, Tokens[Index++]);
        string? Schema = null;
        if (Index + 1 < End && IsSymbol(Sql, Tokens[Index], '.') && IsName(Tokens[Index + 1]))
        {
            Schema = Name;
            Name = ReadIdentifier(Sql, Tokens[Index + 1]);
            Index += 2;
        }
        string? Database = null;
        if (SupportsDatabaseQualifier && Index + 1 < End && IsSymbol(Sql, Tokens[Index], '.') && IsName(Tokens[Index + 1]))
        {
            Database = Schema;
            Schema = Name;
            Name = ReadIdentifier(Sql, Tokens[Index + 1]);
            Index += 2;
        }
        string AliasValue = ReadAlias(Sql, Tokens, Index, End) ?? Name;
        return Schema is null && Locals.TryGetValue(Name, out var Local) ? Local with { Alias = AliasValue } :
            new SqlCompletionSource(Schema, Name, AliasValue, Database: Database);
    }

    private static string? ReadAlias(string Sql, List<SqlToken> Tokens, int Index, int End)
    {
        bool ExplicitAlias = Index < End && IsWord(Sql, Tokens[Index], "AS");
        if (ExplicitAlias)
        {
            Index++;
        }
        return Index < End && (ExplicitAlias ? IsName(Tokens[Index]) : Tokens[Index].Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier)
            ? ReadIdentifier(Sql, Tokens[Index]) : null;
    }

    private static List<string> ReadProjection(string Sql, List<SqlToken> Tokens,
        Dictionary<int, int> Parentheses, int Start, int End)
    {
        if (Start >= End || !IsWord(Sql, Tokens[Start], "SELECT"))
        {
            return [];
        }
        var Columns = new List<string>();
        int ItemStart = Start + 1;
        if (ItemStart < End && (IsWord(Sql, Tokens[ItemStart], "DISTINCT") || IsWord(Sql, Tokens[ItemStart], "ALL")))
        {
            ItemStart++;
        }
        int Index = ItemStart;
        while (Index <= End)
        {
            if (Index < End && Parentheses.TryGetValue(Index, out int Close))
            {
                Index = Close + 1;
                continue;
            }
            bool Stop = Index == End || IsWord(Sql, Tokens[Index], "FROM") || IsWord(Sql, Tokens[Index], "UNION");
            if (Stop || IsSymbol(Sql, Tokens[Index], ','))
            {
                if (Index > ItemStart && IsName(Tokens[Index - 1]) &&
                    (Index == ItemStart + 1 || IsWord(Sql, Tokens[Index - 2], "AS") ||
                     IsSimpleName(Sql, Tokens, ItemStart, Index)))
                {
                    Columns.Add(ReadIdentifier(Sql, Tokens[Index - 1]));
                }
                ItemStart = Index + 1;
                if (Stop)
                {
                    break;
                }
            }
            Index++;
        }
        return Columns;
    }

    private static bool IsSimpleName(string Sql, List<SqlToken> Tokens, int Start, int End)
    {
        for (int Index = Start; Index < End; Index++)
        {
            if (!((Index - Start) % 2 == 0 ? IsName(Tokens[Index]) : IsSymbol(Sql, Tokens[Index], '.')))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsFromList(string Sql, List<SqlToken> Tokens, Dictionary<int, int> Parentheses, QueryScope Scope, int End)
    {
        bool From = false;
        for (int Index = Scope.Start; Index < End; Index++)
        {
            if (IsWord(Sql, Tokens[Index], "FROM"))
            {
                From = true;
            }
            else if (EndsFromList(Sql, Tokens[Index]))
            {
                From = false;
            }
            if (Parentheses.TryGetValue(Index, out int Close))
            {
                Index = Close;
            }
        }
        return From;
    }

    private static bool IsJoin(string Sql, SqlToken Token, string? AdditionalJoinKeyword) =>
        IsWord(Sql, Token, "JOIN") || (AdditionalJoinKeyword is not null && IsWord(Sql, Token, AdditionalJoinKeyword));

    private static bool ExpectsTable(string Sql, SqlToken Token, string? AdditionalJoinKeyword) =>
        IsWord(Sql, Token, "FROM") || IsJoin(Sql, Token, AdditionalJoinKeyword) ||
        IsWord(Sql, Token, "UPDATE") || IsWord(Sql, Token, "INTO") || IsWord(Sql, Token, "TABLE");

    private static bool EndsFromList(string Sql, SqlToken Token) =>
        IsWord(Sql, Token, "WHERE") || IsWord(Sql, Token, "GROUP") || IsWord(Sql, Token, "ORDER") ||
        IsWord(Sql, Token, "LIMIT") || IsWord(Sql, Token, "UNION") || IsWord(Sql, Token, "ON") ||
        IsWord(Sql, Token, "HAVING") || IsWord(Sql, Token, "SET") || IsWord(Sql, Token, "WINDOW");

    private static bool IsWord(string Sql, SqlToken Token, string Word) =>
        Token.Kind is SqlTokenKind.Identifier or SqlTokenKind.Keyword or SqlTokenKind.Function &&
        Sql.AsSpan(Token.Start, Token.Length).Equals(Word, StringComparison.OrdinalIgnoreCase);

    private static bool IsSymbol(string Sql, SqlToken Token, char Symbol) =>
        Token.Kind == SqlTokenKind.Symbol && Sql[Token.Start] == Symbol;

    private static bool IsName(SqlToken Token) =>
        Token.Kind is SqlTokenKind.Identifier or SqlTokenKind.Keyword or SqlTokenKind.Function or SqlTokenKind.QuotedIdentifier;

    private static string ReadIdentifier(string Sql, SqlToken Token, int? Before = null)
    {
        int End = Before ?? Token.End;
        if (Token.Kind != SqlTokenKind.QuotedIdentifier)
        {
            return Sql[Token.Start..End];
        }
        int Start = Math.Min(End, Token.Start + 1);
        if (End == Token.End && Token.Complete)
        {
            End--;
        }
        char Quote = Sql[Token.Start] == '[' ? ']' : Sql[Token.Start];
        string Delimiter = Quote.ToString();
        return Sql[Start..Math.Max(Start, End)].Replace(Delimiter + Delimiter, Delimiter, StringComparison.Ordinal);
    }

    private readonly record struct QueryScope(int Start, int End);
}
