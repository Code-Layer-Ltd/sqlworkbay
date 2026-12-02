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
    public static SqlCompletionContext? FindCompletionContext(string sql, int caret,
        IReadOnlyList<SqlToken> lexicalTokens, CancellationToken cancellationToken = default, bool supportsDatabaseQualifier = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(caret);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(caret, sql.Length);
        var tokens = new List<SqlToken>();
        foreach (var token in lexicalTokens)
        {
            if (token.Kind is SqlTokenKind.String or SqlTokenKind.Comment &&
                token.Start < caret && (caret < token.End || caret == token.End && !token.Complete))
            {
                return null;
            }
            if (IsSymbol(sql, token, ';') || token.Kind == SqlTokenKind.BatchSeparator)
            {
                if (token.Start >= caret)
                {
                    break;
                }
                tokens.Clear();
            }
            else if (token.Kind != SqlTokenKind.Comment)
            {
                tokens.Add(token);
            }
        }

        int word = tokens.FindIndex(token => token.Start <= caret && caret <= token.End &&
            (IsName(token) || token.Kind == SqlTokenKind.Variable));
        int start = word < 0 ? caret : tokens[word].Start;
        int length = word < 0 ? 0 : tokens[word].Length;
        string prefix = word < 0 ? "" : ReadIdentifier(sql, tokens[word], caret);
        int previous = word >= 0 ? word - 1 : tokens.FindLastIndex(token => token.End <= start);
        var qualifiers = new List<string>(2);
        while (previous >= 1 && IsSymbol(sql, tokens[previous], '.') && IsName(tokens[previous - 1]))
        {
            qualifiers.Insert(0, ReadIdentifier(sql, tokens[previous - 1]));
            previous -= 2;
        }
        if (qualifiers.Count > (supportsDatabaseQualifier ? 3 : 2))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var parentheses = MatchParentheses(sql, tokens);
        var scopes = FindScopes(sql, caret, tokens, parentheses);
        var localTables = new Dictionary<string, SqlCompletionSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var scope in scopes)
        {
            ReadCtes(sql, tokens, parentheses, scope, localTables);
        }

        var sources = new List<SqlCompletionSource>();
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var scope in scopes.AsEnumerable().Reverse())
        {
            foreach (var source in ReadSources(sql, tokens, parentheses, scope, localTables, supportsDatabaseQualifier))
            {
                if (aliases.Add(source.Alias))
                {
                    sources.Add(source);
                }
            }
        }

        bool table = previous >= 0 && (ExpectsTable(sql, tokens[previous]) ||
            IsSymbol(sql, tokens[previous], ',') && IsFromList(sql, tokens, parentheses, scopes[^1], previous));
        bool schema = previous >= 0 && IsWord(sql, tokens[previous], "USE");
        return new SqlCompletionContext(start, length, prefix, table, schema, qualifiers, sources, localTables.Values.ToArray())
        {
            StartsPredicate = word < 0 && sources.Count > 0 && previous >= 0 &&
                (IsWord(sql, tokens[previous], "WHERE") || IsWord(sql, tokens[previous], "ON") || IsWord(sql, tokens[previous], "HAVING"))
        };
    }

    private static Dictionary<int, int> MatchParentheses(string sql, List<SqlToken> tokens)
    {
        var result = new Dictionary<int, int>();
        var opens = new Stack<int>();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (IsSymbol(sql, tokens[i], '('))
            {
                opens.Push(i);
            }
            else if (IsSymbol(sql, tokens[i], ')') && opens.TryPop(out int open))
            {
                result.Add(open, i);
            }
        }
        foreach (int open in opens)
        {
            result.Add(open, tokens.Count);
        }
        return result;
    }

    private static List<QueryScope> FindScopes(string sql, int caret, List<SqlToken> tokens, Dictionary<int, int> parentheses)
    {
        var scopes = new List<QueryScope> { new(0, tokens.Count) };
        foreach (var (open, close) in parentheses.OrderBy(pair => pair.Key))
        {
            if (open + 1 < close && tokens[open].End <= caret && (close == tokens.Count || caret <= tokens[close].Start) &&
                (IsWord(sql, tokens[open + 1], "SELECT") || IsWord(sql, tokens[open + 1], "WITH")))
            {
                scopes.Add(new QueryScope(open + 1, close));
            }
        }
        return scopes;
    }

    private static void ReadCtes(string sql, List<SqlToken> tokens, Dictionary<int, int> parentheses,
        QueryScope scope, Dictionary<string, SqlCompletionSource> locals)
    {
        int index = scope.Start;
        if (index >= scope.End || !IsWord(sql, tokens[index++], "WITH"))
        {
            return;
        }
        if (index < scope.End && IsWord(sql, tokens[index], "RECURSIVE"))
        {
            index++;
        }

        while (index < scope.End && IsName(tokens[index]))
        {
            string name = ReadIdentifier(sql, tokens[index++]);
            IReadOnlyList<string>? columns = null;
            if (index < scope.End && parentheses.TryGetValue(index, out int endColumns))
            {
                columns = tokens.Skip(index + 1).Take(endColumns - index - 1).Where(IsName)
                    .Select(token => ReadIdentifier(sql, token)).ToArray();
                index = endColumns + 1;
            }
            if (index + 1 >= scope.End || !IsWord(sql, tokens[index], "AS") ||
                !parentheses.TryGetValue(index + 1, out int endQuery))
            {
                break;
            }
            columns ??= ReadProjection(sql, tokens, parentheses, index + 2, endQuery);
            locals[name] = new SqlCompletionSource(null, name, name, columns);
            index = endQuery + 1;
            if (index >= scope.End || !IsSymbol(sql, tokens[index++], ','))
            {
                break;
            }
        }
    }

    private static IEnumerable<SqlCompletionSource> ReadSources(string sql, List<SqlToken> tokens, Dictionary<int, int> parentheses,
        QueryScope scope, Dictionary<string, SqlCompletionSource> locals, bool supportsDatabaseQualifier)
    {
        bool fromList = false;
        for (int index = scope.Start; index < scope.End; index++)
        {
            var token = tokens[index];
            bool from = IsWord(sql, token, "FROM");
            bool join = IsWord(sql, token, "JOIN") || IsWord(sql, token, "STRAIGHT_JOIN");
            bool dml = index == scope.Start && IsWord(sql, token, "UPDATE") ||
                IsWord(sql, token, "INTO") && (IsWord(sql, tokens[scope.Start], "INSERT") || IsWord(sql, tokens[scope.Start], "REPLACE"));
            if ((from || join || dml || fromList && IsSymbol(sql, token, ',')) &&
                TryReadSource(sql, tokens, parentheses, index + 1, scope.End, locals, supportsDatabaseQualifier) is { } source)
            {
                yield return source;
            }
            if (from || join || EndsFromList(sql, token))
            {
                fromList = from;
            }
            if (parentheses.TryGetValue(index, out int end))
            {
                index = end;
            }
        }
    }

    private static SqlCompletionSource? TryReadSource(string sql, List<SqlToken> tokens, Dictionary<int, int> parentheses,
        int index, int end, Dictionary<string, SqlCompletionSource> locals, bool supportsDatabaseQualifier)
    {
        if (index >= end)
        {
            return null;
        }
        if (parentheses.TryGetValue(index, out int innerEnd))
        {
            string? derivedAlias = ReadAlias(sql, tokens, innerEnd + 1, end);
            return derivedAlias is null ? null : new SqlCompletionSource(null, derivedAlias, derivedAlias,
                ReadProjection(sql, tokens, parentheses, index + 1, innerEnd));
        }
        if (!IsName(tokens[index]) || ExpectsTable(sql, tokens[index]) || EndsFromList(sql, tokens[index]))
        {
            return null;
        }

        string name = ReadIdentifier(sql, tokens[index++]);
        string? schema = null;
        if (index + 1 < end && IsSymbol(sql, tokens[index], '.') && IsName(tokens[index + 1]))
        {
            schema = name;
            name = ReadIdentifier(sql, tokens[index + 1]);
            index += 2;
        }
        string? database = null;
        if (supportsDatabaseQualifier && index + 1 < end && IsSymbol(sql, tokens[index], '.') && IsName(tokens[index + 1]))
        {
            database = schema;
            schema = name;
            name = ReadIdentifier(sql, tokens[index + 1]);
            index += 2;
        }
        string alias = ReadAlias(sql, tokens, index, end) ?? name;
        return schema is null && locals.TryGetValue(name, out var local) ? local with { Alias = alias } :
            new SqlCompletionSource(schema, name, alias, Database: database);
    }

    private static string? ReadAlias(string sql, List<SqlToken> tokens, int index, int end)
    {
        bool explicitAlias = index < end && IsWord(sql, tokens[index], "AS");
        if (explicitAlias)
        {
            index++;
        }
        return index < end && (explicitAlias ? IsName(tokens[index]) : tokens[index].Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier)
            ? ReadIdentifier(sql, tokens[index]) : null;
    }

    private static IReadOnlyList<string> ReadProjection(string sql, List<SqlToken> tokens,
        Dictionary<int, int> parentheses, int start, int end)
    {
        if (start >= end || !IsWord(sql, tokens[start], "SELECT"))
        {
            return [];
        }
        var columns = new List<string>();
        int itemStart = start + 1;
        if (itemStart < end && (IsWord(sql, tokens[itemStart], "DISTINCT") || IsWord(sql, tokens[itemStart], "ALL")))
        {
            itemStart++;
        }
        int index = itemStart;
        while (index <= end)
        {
            if (index < end && parentheses.TryGetValue(index, out int close))
            {
                index = close + 1;
                continue;
            }
            bool stop = index == end || IsWord(sql, tokens[index], "FROM") || IsWord(sql, tokens[index], "UNION");
            if (stop || IsSymbol(sql, tokens[index], ','))
            {
                if (index > itemStart && IsName(tokens[index - 1]) &&
                    (index == itemStart + 1 || IsWord(sql, tokens[index - 2], "AS") ||
                     IsSimpleName(sql, tokens, itemStart, index)))
                {
                    columns.Add(ReadIdentifier(sql, tokens[index - 1]));
                }
                itemStart = index + 1;
                if (stop)
                {
                    break;
                }
            }
            index++;
        }
        return columns;
    }

    private static bool IsSimpleName(string sql, List<SqlToken> tokens, int start, int end)
    {
        for (int index = start; index < end; index++)
        {
            if (!((index - start) % 2 == 0 ? IsName(tokens[index]) : IsSymbol(sql, tokens[index], '.')))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsFromList(string sql, List<SqlToken> tokens, Dictionary<int, int> parentheses, QueryScope scope, int end)
    {
        bool from = false;
        for (int index = scope.Start; index < end; index++)
        {
            if (IsWord(sql, tokens[index], "FROM"))
            {
                from = true;
            }
            else if (EndsFromList(sql, tokens[index]))
            {
                from = false;
            }
            if (parentheses.TryGetValue(index, out int close))
            {
                index = close;
            }
        }
        return from;
    }

    private static bool ExpectsTable(string sql, SqlToken token) =>
        IsWord(sql, token, "FROM") || IsWord(sql, token, "JOIN") || IsWord(sql, token, "STRAIGHT_JOIN") ||
        IsWord(sql, token, "UPDATE") || IsWord(sql, token, "INTO") || IsWord(sql, token, "TABLE");

    private static bool EndsFromList(string sql, SqlToken token) =>
        IsWord(sql, token, "WHERE") || IsWord(sql, token, "GROUP") || IsWord(sql, token, "ORDER") ||
        IsWord(sql, token, "LIMIT") || IsWord(sql, token, "UNION") || IsWord(sql, token, "ON") ||
        IsWord(sql, token, "HAVING") || IsWord(sql, token, "SET") || IsWord(sql, token, "WINDOW");

    private static bool IsWord(string sql, SqlToken token, string word) =>
        token.Kind is SqlTokenKind.Identifier or SqlTokenKind.Keyword or SqlTokenKind.Function &&
        sql.AsSpan(token.Start, token.Length).Equals(word, StringComparison.OrdinalIgnoreCase);

    private static bool IsSymbol(string sql, SqlToken token, char symbol) =>
        token.Kind == SqlTokenKind.Symbol && sql[token.Start] == symbol;

    private static bool IsName(SqlToken token) =>
        token.Kind is SqlTokenKind.Identifier or SqlTokenKind.Keyword or SqlTokenKind.Function or SqlTokenKind.QuotedIdentifier;

    private static string ReadIdentifier(string sql, SqlToken token, int? before = null)
    {
        int end = before ?? token.End;
        if (token.Kind != SqlTokenKind.QuotedIdentifier)
        {
            return sql[token.Start..end];
        }
        int start = Math.Min(end, token.Start + 1);
        if (end == token.End && token.Complete)
        {
            end--;
        }
        char quote = sql[token.Start] == '[' ? ']' : sql[token.Start];
        string delimiter = quote.ToString();
        return sql[start..Math.Max(start, end)].Replace(delimiter + delimiter, delimiter, StringComparison.Ordinal);
    }

    private readonly record struct QueryScope(int Start, int End);
}
