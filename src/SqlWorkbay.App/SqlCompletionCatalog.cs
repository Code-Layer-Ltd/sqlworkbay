using System.Collections.Concurrent;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed record SqlCompletionOption(string Label, string InsertText, string Detail, int Priority);

internal sealed class SqlCompletionCatalog(WorkbayServer Server, IReadOnlyList<string> Databases)
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<string, CacheEntry<DatabaseObject>> Objects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CacheEntry<string>> Schemas = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Database, string? Schema, string Table), CacheEntry<CatalogColumn>> Columns = [];
    private bool SuggestDatabases => Server.Provider.HasServerFields &&
        (!Server.Supports(DatabaseFeatures.Schemas) || Server.Provider.DatabaseQualifier);

    internal async Task<IReadOnlyList<SqlCompletionOption>> FindAsync(SqlCompletionContext Context, string? Database, CancellationToken Token)
    {
        string Prefix = Context.Prefix;
        if (Context.SchemaPosition)
        {
            return SuggestDatabases ? Names(Databases, Prefix, "Database", Suffix: "").ToArray() : [];
        }
        if (Context.TablePosition)
        {
            return await FindTablesAsync(Context, Database, Token).ConfigureAwait(false);
        }
        if (Context.Qualifiers.Count > 0)
        {
            string Name = Context.Qualifiers[^1];
            var Source = Context.Qualifiers.Count switch
            {
                3 => new SqlCompletionSource(Context.Qualifiers[1], Name, Name, Database: Context.Qualifiers[0]),
                2 => new SqlCompletionSource(Context.Qualifiers[0], Name, Name),
                _ => Context.Sources.FirstOrDefault(Item => Item.Alias.Equals(Name, StringComparison.Ordinal)) ??
                    UniqueAlias(Context.Sources, Name) ?? new SqlCompletionSource(null, Name, Name)
            };
            var Columns = await ReadColumnsAsync(Source, Database, Token).ConfigureAwait(false);
            return Columns.Where(Column => Matches(Column.Name, Prefix))
                .Select(Column => Named(Column.Name, Column.Definition, 0)).ToArray();
        }

        var MatchesBySource = new List<(string Alias, CatalogColumn Column)>();
        foreach (var Group in Context.Sources.Chunk(6))
        {
            var MatchesValue = await Task.WhenAll(Group.Select(async Source =>
            {
                var Columns = await ReadColumnsAsync(Source, Database, Token).ConfigureAwait(false);
                return Columns.Where(Column => Matches(Column.Name, Prefix)).Select(Column => (Source.Alias, Column: Column));
            })).ConfigureAwait(false);
            MatchesBySource.AddRange(MatchesValue.SelectMany(Items => Items));
        }
        return MatchesBySource.GroupBy(Item => Item.Column.Name, StringComparer.OrdinalIgnoreCase)
            .SelectMany(Group => Group.Count() == 1
                ? Group.Select(Item => Named(Item.Column.Name, Item.Column.Definition, 1))
                : Group.Select(Item => new SqlCompletionOption($"{Item.Alias}.{Item.Column.Name}",
                    $"{Server.Quote(Item.Alias)}.{Server.Quote(Item.Column.Name)}", Item.Column.Definition, 1)))
            .ToArray();
    }

    private async Task<IReadOnlyList<SqlCompletionOption>> FindTablesAsync(SqlCompletionContext Context, string? Database, CancellationToken Token)
    {
        string Prefix = Context.Prefix;
        var Qualifiers = Context.Qualifiers;
        var Results = Qualifiers.Count == 0 && SuggestDatabases ? Names(Databases, Prefix, "Database", ".").ToList() : [];
        if (!Server.Supports(DatabaseFeatures.Schemas))
        {
            string? Target = Qualifiers.Count switch
            {
                0 => Database,
                1 when Server.Provider.HasServerFields => Qualifiers[0],
                1 when Server.Provider.UsesRdsData && FindName(Databases, Qualifiers[0]) is { } RdsDatabase => RdsDatabase,
                1 when Server.Provider.FixedSchema?.Equals(Qualifiers[0], StringComparison.OrdinalIgnoreCase) == true => Database,
                _ => null
            };
            if (Target is not null)
            {
                var Objects = await ReadObjectsAsync(Target, Token).ConfigureAwait(false);
                Results.AddRange(Objects.Where(Item => Matches(Item.Name, Prefix)).Select(Item => Named(Item.Name, ObjectLabel(Item), 1)));
            }
            return Results;
        }

        if (Server.Provider.DatabaseQualifier && Qualifiers.Count == 1 && FindName(Databases, Qualifiers[0]) is { } NamedDatabase)
        {
            var Schemas = await ReadSchemasAsync(NamedDatabase, Token).ConfigureAwait(false);
            Results.AddRange(Names(Schemas, Prefix, "Schema", "."));
        }
        string? ObjectDatabase = Qualifiers.Count == 2 ? FindName(Databases, Qualifiers[0]) ?? Qualifiers[0] : Database;
        if (ObjectDatabase is null || Qualifiers.Count > (Server.Provider.DatabaseQualifier ? 2 : 1))
        {
            return Results;
        }

        string? RequestedSchema = Qualifiers.Count > 0 ? Qualifiers[^1] : null;
        if (RequestedSchema is null)
        {
            var Schemas = await ReadSchemasAsync(ObjectDatabase, Token).ConfigureAwait(false);
            Results.AddRange(Names(Schemas, Prefix, "Schema", "."));
        }
        var ObjectsInDatabase = await ReadObjectsAsync(ObjectDatabase, Token).ConfigureAwait(false);
        string? ExactSchema = RequestedSchema is null ? null : FindName(ObjectsInDatabase.Select(Item => Item.Schema).Distinct(), RequestedSchema);
        Results.AddRange(ObjectsInDatabase.Where(Item => (RequestedSchema is null || Item.Schema == ExactSchema) && Matches(Item.Name, Prefix))
            .Select(Item => RequestedSchema is null && Item.Schema.Length > 0
                ? new SqlCompletionOption(Item.Name, $"{Server.Quote(Item.Schema)}.{Server.Quote(Item.Name)}",
                    $"{ObjectLabel(Item)} · {Item.Schema}", 1)
                : Named(Item.Name, ObjectLabel(Item), 1)));
        return Results;
    }

    internal Task<IReadOnlyList<string>> ReadSchemasAsync(string Database, CancellationToken Token) =>
        ReadCachedAsync(Schemas, Database, Key => Server.Connection.ListSchemasAsync(Key, Token), Token);

    internal Task<IReadOnlyList<DatabaseObject>> ReadObjectsAsync(string Database, CancellationToken Token) =>
        ReadCachedAsync(Objects, Database, Key => Server.ListObjectsAsync(Key, Token), Token);

    internal async Task<string?> FindMissingTableAsync(SqlTableReference Table, string? ActiveDatabase, CancellationToken Token)
    {
        string? Database = Table.Database is { } Qualified ? FindName(Databases, Qualified) : ActiveDatabase;
        if (Database is null)
        {
            return null;
        }

        var Items = await ReadObjectsAsync(Database, Token).ConfigureAwait(false);
        // A case-insensitive match is sufficient to suppress a diagnostic on any server.
        return Items.Any(Item => Item.Name.Equals(Table.Name, StringComparison.OrdinalIgnoreCase))
            ? null : $"Table “{Table.Name}” is missing from the catalog for “{Database}”.";
    }

    private Task<IReadOnlyList<CatalogColumn>> ReadColumnsAsync(SqlCompletionSource Source, string? Database, CancellationToken Token)
    {
        if (Source.ProjectedColumns is not null)
        {
            return Task.FromResult<IReadOnlyList<CatalogColumn>>(Source.ProjectedColumns.Select(Name => new CatalogColumn(Name, "Column")).ToArray());
        }
        if ((Server.Provider.IsFile && Source.Schema is not null &&
                Server.Provider.FixedSchema?.Equals(Source.Schema, StringComparison.OrdinalIgnoreCase) != true) ||
            (!Server.Provider.DatabaseQualifier && Source.Database is not null))
        {
            return Task.FromResult<IReadOnlyList<CatalogColumn>>([]);
        }
        bool Schemas = Server.Supports(DatabaseFeatures.Schemas);
        string? Target = Schemas || Server.Provider.IsFile ? Source.Database ?? Database : Source.Schema ?? Database;
        if (Server.Provider.UsesRdsData && Target is not null)
        {
            Target = FindName(Databases, Target);
        }
        return Target is null || (Server.Provider.DatabaseQualifier && Source.Table.StartsWith('#'))
            ? Task.FromResult<IReadOnlyList<CatalogColumn>>([]) :
            ReadCachedAsync(Columns, (Database: Target, Source.Schema, Source.Table),
                Key => Server.Connection.ListCompletionColumnsAsync(Key.Database, Key.Schema, Key.Table, Token), Token);
    }

    private static async Task<IReadOnlyList<T>> ReadCachedAsync<TKey, T>(ConcurrentDictionary<TKey, CacheEntry<T>> Cache,
        TKey Key, Func<TKey, Task<IReadOnlyList<T>>> Read, CancellationToken Token) where TKey : notnull
    {
        Token.ThrowIfCancellationRequested();
        var Item = Cache.GetOrAdd(Key, static _ => new CacheEntry<T>());
        await Item.Gate.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            if (Item.Value is { } Cached && DateTime.UtcNow - Item.CachedAt <= CacheLifetime)
            {
                return Cached;
            }
            var Values = await Read(Key).ConfigureAwait(false);
            Token.ThrowIfCancellationRequested();
            Item.Value = Values;
            Item.CachedAt = DateTime.UtcNow;
            return Values;
        }
        finally
        {
            Item.Gate.Release();
        }
    }

    private IEnumerable<SqlCompletionOption> Names(IEnumerable<string> Names, string Prefix, string Detail, string Suffix) =>
        Names.Where(Name => Matches(Name, Prefix)).Select(Name => new SqlCompletionOption(Name, Server.Quote(Name) + Suffix, Detail, 2));

    private SqlCompletionOption Named(string Name, string Detail, int Priority) => new(Name, Server.Quote(Name), Detail, Priority);

    internal static bool Matches(string Name, string Prefix) => Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    private static string ObjectLabel(DatabaseObject Item) => Item.Kind == DatabaseObjectKind.View ? "View" : "Table";

    private static string? FindName(IEnumerable<string> Names, string Name)
    {
        var Matches = Names.Where(Candidate => Candidate.Equals(Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return Matches.Contains(Name, StringComparer.Ordinal) ? Name : Matches.Length == 1 ? Matches[0] : null;
    }

    private static SqlCompletionSource? UniqueAlias(IEnumerable<SqlCompletionSource> Sources, string Name)
    {
        var Matches = Sources.Where(Source => Source.Alias.Equals(Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return Matches.Length == 1 ? Matches[0] : null;
    }

    private sealed class CacheEntry<T>
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal IReadOnlyList<T>? Value { get; set; }
        internal DateTime CachedAt { get; set; }
    }
}
