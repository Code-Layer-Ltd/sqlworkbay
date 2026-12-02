using System.Collections.Concurrent;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed record SqlCompletionOption(string Label, string InsertText, string Detail, int Priority);

internal sealed class SqlCompletionCatalog(WorkbayServer server, IReadOnlyList<string> databases)
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<string, CacheEntry<DatabaseObject>> _objects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CacheEntry<string>> _schemas = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Database, string? Schema, string Table), CacheEntry<CatalogColumn>> _columns = [];
    private bool SuggestDatabases => server.Provider.HasServerFields &&
        (!server.Supports(DatabaseFeatures.Schemas) || server.Provider.DatabaseQualifier);

    internal async Task<IReadOnlyList<SqlCompletionOption>> FindAsync(SqlCompletionContext context, string? database, CancellationToken token)
    {
        string prefix = context.Prefix;
        if (context.SchemaPosition)
        {
            return SuggestDatabases ? Names(databases, prefix, "Database", suffix: "").ToArray() : [];
        }
        if (context.TablePosition)
        {
            return await FindTablesAsync(context, database, token).ConfigureAwait(false);
        }
        if (context.Qualifiers.Count > 0)
        {
            string name = context.Qualifiers[^1];
            var source = context.Qualifiers.Count switch
            {
                3 => new SqlCompletionSource(context.Qualifiers[1], name, name, Database: context.Qualifiers[0]),
                2 => new SqlCompletionSource(context.Qualifiers[0], name, name),
                _ => context.Sources.FirstOrDefault(item => item.Alias.Equals(name, StringComparison.Ordinal)) ??
                    UniqueAlias(context.Sources, name) ?? new SqlCompletionSource(null, name, name)
            };
            var columns = await ReadColumnsAsync(source, database, token).ConfigureAwait(false);
            return columns.Where(column => Matches(column.Name, prefix))
                .Select(column => Named(column.Name, column.Definition, 0)).ToArray();
        }

        var matchesBySource = new List<(string Alias, CatalogColumn Column)>();
        foreach (var group in context.Sources.Chunk(6))
        {
            var matches = await Task.WhenAll(group.Select(async source =>
            {
                var columns = await ReadColumnsAsync(source, database, token).ConfigureAwait(false);
                return columns.Where(column => Matches(column.Name, prefix)).Select(column => (source.Alias, Column: column));
            })).ConfigureAwait(false);
            matchesBySource.AddRange(matches.SelectMany(items => items));
        }
        return matchesBySource.GroupBy(item => item.Column.Name, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group => group.Count() == 1
                ? group.Select(item => Named(item.Column.Name, item.Column.Definition, 1))
                : group.Select(item => new SqlCompletionOption($"{item.Alias}.{item.Column.Name}",
                    $"{server.Quote(item.Alias)}.{server.Quote(item.Column.Name)}", item.Column.Definition, 1)))
            .ToArray();
    }

    private async Task<IReadOnlyList<SqlCompletionOption>> FindTablesAsync(SqlCompletionContext context, string? database, CancellationToken token)
    {
        string prefix = context.Prefix;
        var qualifiers = context.Qualifiers;
        var results = qualifiers.Count == 0 && SuggestDatabases ? Names(databases, prefix, "Database", ".").ToList() : [];
        if (!server.Supports(DatabaseFeatures.Schemas))
        {
            string? target = qualifiers.Count switch
            {
                0 => database,
                1 when server.Provider.HasServerFields => qualifiers[0],
                1 when server.Provider.FixedSchema?.Equals(qualifiers[0], StringComparison.OrdinalIgnoreCase) == true => database,
                _ => null
            };
            if (target is not null)
            {
                var objects = await ReadObjectsAsync(target, token).ConfigureAwait(false);
                results.AddRange(objects.Where(item => Matches(item.Name, prefix)).Select(item => Named(item.Name, ObjectLabel(item), 1)));
            }
            return results;
        }

        if (server.Provider.DatabaseQualifier && qualifiers.Count == 1 && FindName(databases, qualifiers[0]) is { } namedDatabase)
        {
            var schemas = await ReadSchemasAsync(namedDatabase, token).ConfigureAwait(false);
            results.AddRange(Names(schemas, prefix, "Schema", "."));
        }
        string? objectDatabase = qualifiers.Count == 2 ? FindName(databases, qualifiers[0]) ?? qualifiers[0] : database;
        if (objectDatabase is null || qualifiers.Count > (server.Provider.DatabaseQualifier ? 2 : 1))
        {
            return results;
        }

        string? requestedSchema = qualifiers.LastOrDefault();
        if (requestedSchema is null)
        {
            var schemas = await ReadSchemasAsync(objectDatabase, token).ConfigureAwait(false);
            results.AddRange(Names(schemas, prefix, "Schema", "."));
        }
        var objectsInDatabase = await ReadObjectsAsync(objectDatabase, token).ConfigureAwait(false);
        string? exactSchema = requestedSchema is null ? null : FindName(objectsInDatabase.Select(item => item.Schema).Distinct(), requestedSchema);
        results.AddRange(objectsInDatabase.Where(item => (requestedSchema is null || item.Schema == exactSchema) && Matches(item.Name, prefix))
            .Select(item => requestedSchema is null && item.Schema.Length > 0
                ? new SqlCompletionOption(item.Name, $"{server.Quote(item.Schema)}.{server.Quote(item.Name)}",
                    $"{ObjectLabel(item)} · {item.Schema}", 1)
                : Named(item.Name, ObjectLabel(item), 1)));
        return results;
    }

    private Task<IReadOnlyList<string>> ReadSchemasAsync(string database, CancellationToken token) =>
        ReadCachedAsync(_schemas, database, key => server.Connection.ListSchemasAsync(key, token), token);

    private Task<IReadOnlyList<DatabaseObject>> ReadObjectsAsync(string database, CancellationToken token) =>
        ReadCachedAsync(_objects, database, key => server.ListObjectsAsync(key, token), token);

    private Task<IReadOnlyList<CatalogColumn>> ReadColumnsAsync(SqlCompletionSource source, string? database, CancellationToken token)
    {
        if (source.ProjectedColumns is not null)
        {
            return Task.FromResult<IReadOnlyList<CatalogColumn>>(source.ProjectedColumns.Select(name => new CatalogColumn(name, "Column")).ToArray());
        }
        if ((server.Provider.IsFile && source.Schema is not null &&
                server.Provider.FixedSchema?.Equals(source.Schema, StringComparison.OrdinalIgnoreCase) != true) ||
            (!server.Provider.DatabaseQualifier && source.Database is not null))
        {
            return Task.FromResult<IReadOnlyList<CatalogColumn>>([]);
        }
        bool schemas = server.Supports(DatabaseFeatures.Schemas);
        string? target = schemas || server.Provider.IsFile ? source.Database ?? database : source.Schema ?? database;
        return target is null || server.Provider.DatabaseQualifier && source.Table.StartsWith('#')
            ? Task.FromResult<IReadOnlyList<CatalogColumn>>([]) :
            ReadCachedAsync(_columns, (Database: target, source.Schema, source.Table),
                key => server.Connection.ListCompletionColumnsAsync(key.Database, key.Schema, key.Table, token), token);
    }

    private static async Task<IReadOnlyList<T>> ReadCachedAsync<TKey, T>(ConcurrentDictionary<TKey, CacheEntry<T>> cache,
        TKey key, Func<TKey, Task<IReadOnlyList<T>>> read, CancellationToken token) where TKey : notnull
    {
        token.ThrowIfCancellationRequested();
        if (cache.TryGetValue(key, out var item) && DateTime.UtcNow - item.CachedAt <= CacheLifetime)
        {
            return item.Value;
        }
        var values = await read(key).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        cache[key] = new CacheEntry<T>(values, DateTime.UtcNow);
        return values;
    }

    private IEnumerable<SqlCompletionOption> Names(IEnumerable<string> names, string prefix, string detail, string suffix) =>
        names.Where(name => Matches(name, prefix)).Select(name => new SqlCompletionOption(name, server.Quote(name) + suffix, detail, 2));

    private SqlCompletionOption Named(string name, string detail, int priority) => new(name, server.Quote(name), detail, priority);

    internal static bool Matches(string name, string prefix) => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    private static string ObjectLabel(DatabaseObject item) => item.Kind == DatabaseObjectKind.View ? "View" : "Table";

    private static string? FindName(IEnumerable<string> names, string name)
    {
        var matches = names.Where(candidate => candidate.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Contains(name, StringComparer.Ordinal) ? name : matches.Length == 1 ? matches[0] : null;
    }

    private static SqlCompletionSource? UniqueAlias(IEnumerable<SqlCompletionSource> sources, string name)
    {
        var matches = sources.Where(source => source.Alias.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private sealed record CacheEntry<T>(IReadOnlyList<T> Value, DateTime CachedAt);
}
