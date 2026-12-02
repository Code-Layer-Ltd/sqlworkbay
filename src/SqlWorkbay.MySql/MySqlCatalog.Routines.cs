using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog
{
    private const string RoutineSchemaFilter = """
        ROUTINE_SCHEMA = ?schema AND CAST(ROUTINE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
        """;

    public Task<IReadOnlyList<DatabaseObject>> ListRoutinesAsync(string schema, DatabaseObjectKind kind, CancellationToken token) =>
        ReadMetadataAsync($"""
            SELECT ROUTINE_NAME FROM INFORMATION_SCHEMA.ROUTINES
            WHERE {RoutineSchemaFilter} AND ROUTINE_TYPE = ?type
            ORDER BY ROUTINE_NAME;
            """, command =>
        {
            command.Parameters.AddWithValue("schema", schema);
            command.Parameters.AddWithValue("type", RoutineKeyword(kind));
        }, row => new DatabaseObject(schema, row.GetString(0), kind), token);

    public async Task<RoutineDefinition> ReadRoutineDefinitionAsync(DatabaseObject routine, bool scriptChanges, CancellationToken token)
    {
        var definition = await ReadCreateRoutineAsync(routine, token).ConfigureAwait(false);
        if (definition is null)
        {
            return new RoutineDefinition(null, "The routine may have been removed or this account may lack access. Refresh Object Explorer to reload it.");
        }
        if (definition.Sql is null)
        {
            return new RoutineDefinition(null, "MySQL withheld the definition. Ask for SHOW_ROUTINE access or open it as the routine definer.");
        }
        if (!scriptChanges)
        {
            return new RoutineDefinition(definition.Sql, $"Saved SQL mode: {(definition.Mode.Length == 0 ? "(empty)" : definition.Mode)}");
        }

        // MySQL cannot alter a routine body in place. Leave DROP disabled in the editable draft.
        string drop = MySqlStatements.Drop(routine).ReplaceLineEndings("\n-- ");
        string mode = definition.Mode.Replace("'", "''", StringComparison.Ordinal);
        return new RoutineDefinition($"""
            -- Edit the CREATE statement and review the routine's grants before enabling SET and DROP below.
            -- MySQL commits DROP separately. If CREATE fails, run a corrected CREATE to restore the routine.
            USE {MySqlStatements.QuoteIdentifier(routine.Schema)};
            -- SET SESSION sql_mode = '{mode}';
            -- {drop}

            {definition.Sql}
            """);
    }

    public async Task<RoutineDependencies> ReadRoutineDependenciesAsync(DatabaseObject routine, CancellationToken token)
    {
        _ = RoutineKeyword(routine.Kind);
        var routines = await ReadMetadataAsync($"""
            SELECT ROUTINE_NAME, ROUTINE_TYPE, ROUTINE_DEFINITION, SQL_MODE, @@lower_case_table_names
            FROM INFORMATION_SCHEMA.ROUTINES WHERE {RoutineSchemaFilter};
            """, command => command.Parameters.AddWithValue("schema", routine.Schema),
            row => new MySqlRoutineBody(new DatabaseObject(routine.Schema, row.GetString(0), row.GetString(1) == "PROCEDURE"
                ? DatabaseObjectKind.Procedure : DatabaseObjectKind.Function), ReadOptionalString(row, 2), row.GetString(3),
                row.GetInt32(4) != 0), token).ConfigureAwait(false);

        var selected = routines.FirstOrDefault(body => body.Routine.Kind == routine.Kind &&
            body.Routine.Name.Equals(routine.Name, StringComparison.OrdinalIgnoreCase));
        if (selected is null)
        {
            return new RoutineDependencies([], "The routine is no longer visible. Refresh Object Explorer to reload it.");
        }

        var schemaComparer = selected.IgnoreTableNameCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var selectedDefinition = await ReadCreateRoutineAsync(routine, token).ConfigureAwait(false);
        var entries = new HashSet<RoutineDependency>();
        if (selectedDefinition is { Sql: { } sql })
        {
            var references = MySqlRoutineReferences.Find(sql, selectedDefinition.Mode, token, includesDeclaration: true);
            await AddMySqlReferencesAsync(routine.Schema, routines, references, schemaComparer, entries, token).ConfigureAwait(false);
        }

        // INFORMATION_SCHEMA can normalize escaped quotes inside routine bodies. Read the original
        // definition for likely callers when the target name contains either identifier delimiter.
        var nameParts = routine.Name.Split('`', '"');
        string searchTerm = nameParts.MaxBy(part => part.Length)!;
        foreach (var body in routines)
        {
            token.ThrowIfCancellationRequested();
            if (body == selected || body.Body is not { } otherSql || !otherSql.Contains(searchTerm, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var references = nameParts.Length == 1
                ? MySqlRoutineReferences.Find(otherSql, body.Mode, token)
                : await ReadOriginalReferencesAsync(body.Routine, token).ConfigureAwait(false);
            if (references.Any(reference => reference.RoutineKind == routine.Kind &&
                (reference.Schema is null || schemaComparer.Equals(reference.Schema, routine.Schema)) &&
                reference.Name.Equals(routine.Name, StringComparison.OrdinalIgnoreCase)))
            {
                entries.Add(Dependency(body.Routine, referencedBy: true));
            }
        }
        if (routine.Kind == DatabaseObjectKind.Function)
        {
            var views = await ReadMetadataAsync("""
                SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.VIEW_ROUTINE_USAGE
                WHERE SPECIFIC_SCHEMA = ?schema AND CAST(SPECIFIC_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
                  AND SPECIFIC_NAME = ?name;
                """, command =>
            {
                command.Parameters.AddWithValue("schema", routine.Schema);
                command.Parameters.AddWithValue("name", routine.Name);
            }, row => new DatabaseObject(row.GetString(0), row.GetString(1), DatabaseObjectKind.View), token).ConfigureAwait(false);
            entries.UnionWith(views.Select(view => Dependency(view, referencedBy: true)));
        }

        string note = "MySQL shows possible static references from visible SQL and view metadata. Incoming routine calls cover this database.";
        if (selectedDefinition?.Sql is null)
        {
            note += " The server withheld the selected routine's body.";
        }
        return new RoutineDependencies(entries.OrderBy(item => item.ReferencedBy).ThenBy(item => item.Schema, StringComparer.Ordinal)
            .ThenBy(item => item.Name, StringComparer.Ordinal).ToArray(), note);
    }

    private async Task<MySqlRoutineSource?> ReadCreateRoutineAsync(DatabaseObject routine, CancellationToken token)
    {
        string name = MySqlStatements.QualifiedName(routine.Schema, routine.Name);
        try
        {
            var definitions = await ReadMetadataAsync($"SHOW CREATE {RoutineKeyword(routine.Kind)} {name}",
                configure: null, row => new MySqlRoutineSource(row.GetString(1), ReadOptionalString(row, 2)), token).ConfigureAwait(false);
            return definitions.SingleOrDefault();
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.StoredProcedureDoesNotExist)
        {
            return null;
        }
    }

    private async Task<IReadOnlyCollection<MySqlRoutineReference>> ReadOriginalReferencesAsync(DatabaseObject routine,
        CancellationToken token)
    {
        var definition = await ReadCreateRoutineAsync(routine, token).ConfigureAwait(false);
        return definition is { Sql: { } sql }
            ? MySqlRoutineReferences.Find(sql, definition.Mode, token, includesDeclaration: true) : [];
    }

    private async Task AddMySqlReferencesAsync(string database, IReadOnlyList<MySqlRoutineBody> localRoutines,
        IReadOnlyCollection<MySqlRoutineReference> references, StringComparer schemaComparer, HashSet<RoutineDependency> entries,
        CancellationToken token)
    {
        var bySchema = references.GroupBy(reference => reference.Schema ?? database, schemaComparer).ToArray();
        var schemas = bySchema.Any(group => !schemaComparer.Equals(group.Key, database))
            ? await ListSchemasAsync(token).ConfigureAwait(false) : [];
        foreach (var group in bySchema)
        {
            bool local = schemaComparer.Equals(group.Key, database);
            string? schema = local ? database : schemas.FirstOrDefault(name => schemaComparer.Equals(name, group.Key));
            if (schema is null)
            {
                continue;
            }

            foreach (var byKind in group.GroupBy(reference => reference.RoutineKind))
            {
                var candidates = byKind.Key is not { } kind
                    ? await ListObjectsAsync(schema, token).ConfigureAwait(false)
                    : local ? localRoutines.Where(body => body.Routine.Kind == kind).Select(body => body.Routine)
                    : await ListRoutinesAsync(schema, kind, token).ConfigureAwait(false);
                var names = byKind.Select(reference => reference.Name)
                    .ToHashSet(byKind.Key is null ? schemaComparer : StringComparer.OrdinalIgnoreCase);
                entries.UnionWith(candidates.Where(item => names.Contains(item.Name)).Select(item => Dependency(item)));
            }
        }
    }

    private static RoutineDependency Dependency(DatabaseObject item, bool referencedBy = false) =>
        new(item.Name, item.Schema, null, null, MySqlStatements.ObjectKeyword(item.Kind), referencedBy);

    private static string RoutineKeyword(DatabaseObjectKind kind) => kind is DatabaseObjectKind.Procedure or DatabaseObjectKind.Function
        ? MySqlStatements.ObjectKeyword(kind) : throw new ArgumentOutOfRangeException(nameof(kind));

    private sealed record MySqlRoutineSource(string Mode, string? Sql);

    private sealed record MySqlRoutineBody(DatabaseObject Routine, string? Body, string Mode, bool IgnoreTableNameCase);
}
