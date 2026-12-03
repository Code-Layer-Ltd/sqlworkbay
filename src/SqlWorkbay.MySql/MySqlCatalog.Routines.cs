using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog
{
    private const string RoutineSchemaFilter = """
        ROUTINE_SCHEMA = ?schema AND CAST(ROUTINE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
        """;

    public Task<IReadOnlyList<DatabaseObject>> ListRoutinesAsync(string Schema, DatabaseObjectKind Kind, CancellationToken Token) =>
        ReadMetadataAsync($"""
            SELECT ROUTINE_NAME FROM INFORMATION_SCHEMA.ROUTINES
            WHERE {RoutineSchemaFilter} AND ROUTINE_TYPE = ?type
            ORDER BY ROUTINE_NAME;
            """, Command =>
        {
            Command.Parameters.AddWithValue("schema", Schema);
            Command.Parameters.AddWithValue("type", RoutineKeyword(Kind));
        }, Row => new DatabaseObject(Schema, Row.GetString(0), Kind), Token);

    internal Task<IReadOnlyList<DatabaseObject>> ListDatabaseRoutinesAsync(string Schema, CancellationToken Token) =>
        ReadMetadataAsync($"""
            SELECT ROUTINE_NAME, ROUTINE_TYPE FROM INFORMATION_SCHEMA.ROUTINES
            WHERE {RoutineSchemaFilter} AND ROUTINE_TYPE IN ('PROCEDURE', 'FUNCTION')
            ORDER BY ROUTINE_NAME;
            """, Command => Command.Parameters.AddWithValue("schema", Schema),
            Row => new DatabaseObject(Schema, Row.GetString(0),
                Row.GetString(1) == "PROCEDURE" ? DatabaseObjectKind.Procedure : DatabaseObjectKind.Function), Token);

    public async Task<RoutineDefinition> ReadRoutineDefinitionAsync(DatabaseObject Routine, bool ScriptChanges, CancellationToken Token)
    {
        var Definition = await ReadCreateRoutineAsync(Routine, Token).ConfigureAwait(false);
        if (Definition is null)
        {
            return new RoutineDefinition(null, "The routine may have been removed or this account may lack access. Refresh Object Explorer to reload it.");
        }
        if (Definition.Sql is null)
        {
            return new RoutineDefinition(null, "MySQL withheld the definition. Ask for SHOW_ROUTINE access or open it as the routine definer.");
        }
        if (!ScriptChanges)
        {
            return new RoutineDefinition(Definition.Sql, $"Saved SQL mode: {(Definition.Mode.Length == 0 ? "(empty)" : Definition.Mode)}");
        }

        // MySQL cannot alter a routine body in place. Leave DROP disabled in the editable draft.
        string Drop = MySqlStatements.Drop(Routine).ReplaceLineEndings("\n-- ");
        string Mode = Definition.Mode.Replace("'", "''", StringComparison.Ordinal);
        return new RoutineDefinition($"""
            -- Edit the CREATE statement and review the routine's grants before enabling SET and DROP below.
            -- MySQL commits DROP separately. If CREATE fails, run a corrected CREATE to restore the routine.
            USE {MySqlStatements.QuoteIdentifier(Routine.Schema)};
            -- SET SESSION sql_mode = '{Mode}';
            -- {Drop}

            {Definition.Sql}
            """);
    }

    public async Task<RoutineDependencies> ReadRoutineDependenciesAsync(DatabaseObject Routine, CancellationToken Token)
    {
        _ = RoutineKeyword(Routine.Kind);
        var Routines = await ReadMetadataAsync($"""
            SELECT ROUTINE_NAME, ROUTINE_TYPE, ROUTINE_DEFINITION, SQL_MODE, @@lower_case_table_names
            FROM INFORMATION_SCHEMA.ROUTINES WHERE {RoutineSchemaFilter};
            """, Command => Command.Parameters.AddWithValue("schema", Routine.Schema),
            Row => new MySqlRoutineBody(new DatabaseObject(Routine.Schema, Row.GetString(0), Row.GetString(1) == "PROCEDURE"
                ? DatabaseObjectKind.Procedure : DatabaseObjectKind.Function), ReadOptionalString(Row, 2), Row.GetString(3),
                Row.GetInt32(4) != 0), Token).ConfigureAwait(false);

        var Selected = Routines.FirstOrDefault(Body => Body.Routine.Kind == Routine.Kind &&
            Body.Routine.Name.Equals(Routine.Name, StringComparison.OrdinalIgnoreCase));
        if (Selected is null)
        {
            return new RoutineDependencies([], "The routine is no longer visible. Refresh Object Explorer to reload it.");
        }

        var SchemaComparer = Selected.IgnoreTableNameCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var SelectedDefinition = await ReadCreateRoutineAsync(Routine, Token).ConfigureAwait(false);
        var Entries = new HashSet<RoutineDependency>();
        if (SelectedDefinition is { Sql: { } Sql })
        {
            var References = MySqlRoutineReferences.Find(Sql, SelectedDefinition.Mode, Token, IncludesDeclaration: true);
            await AddMySqlReferencesAsync(Routine.Schema, Routines, References, SchemaComparer, Entries, Token).ConfigureAwait(false);
        }

        // INFORMATION_SCHEMA can normalize escaped quotes inside routine bodies. Read the original
        // definition for likely callers when the target name contains either identifier delimiter.
        var NameParts = Routine.Name.Split('`', '"');
        string SearchTerm = NameParts.MaxBy(Part => Part.Length)!;
        foreach (var Body in Routines)
        {
            Token.ThrowIfCancellationRequested();
            if (Body == Selected || Body.Body is not { } OtherSql || !OtherSql.Contains(SearchTerm, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var References = NameParts.Length == 1
                ? MySqlRoutineReferences.Find(OtherSql, Body.Mode, Token)
                : await ReadOriginalReferencesAsync(Body.Routine, Token).ConfigureAwait(false);
            if (References.Any(Reference => Reference.RoutineKind == Routine.Kind &&
                (Reference.Schema is null || SchemaComparer.Equals(Reference.Schema, Routine.Schema)) &&
                Reference.Name.Equals(Routine.Name, StringComparison.OrdinalIgnoreCase)))
            {
                Entries.Add(Dependency(Body.Routine, ReferencedBy: true));
            }
        }
        if (Routine.Kind == DatabaseObjectKind.Function)
        {
            var Views = await ReadMetadataAsync("""
                SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.VIEW_ROUTINE_USAGE
                WHERE SPECIFIC_SCHEMA = ?schema AND CAST(SPECIFIC_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
                  AND SPECIFIC_NAME = ?name;
                """, Command =>
            {
                Command.Parameters.AddWithValue("schema", Routine.Schema);
                Command.Parameters.AddWithValue("name", Routine.Name);
            }, Row => new DatabaseObject(Row.GetString(0), Row.GetString(1), DatabaseObjectKind.View), Token).ConfigureAwait(false);
            Entries.UnionWith(Views.Select(View => Dependency(View, ReferencedBy: true)));
        }

        string Note = "MySQL shows possible static references from visible SQL and view metadata. Incoming routine calls cover this database.";
        if (SelectedDefinition?.Sql is null)
        {
            Note += " The server withheld the selected routine's body.";
        }
        return new RoutineDependencies(Entries.OrderBy(Item => Item.ReferencedBy).ThenBy(Item => Item.Schema, StringComparer.Ordinal)
            .ThenBy(Item => Item.Name, StringComparer.Ordinal).ToArray(), Note);
    }

    private async Task<MySqlRoutineSource?> ReadCreateRoutineAsync(DatabaseObject Routine, CancellationToken Token)
    {
        string Name = MySqlStatements.QualifiedName(Routine.Schema, Routine.Name);
        try
        {
            var Definitions = await ReadMetadataAsync($"SHOW CREATE {RoutineKeyword(Routine.Kind)} {Name}",
                Configure: null, Row => new MySqlRoutineSource(Row.GetString(1), ReadOptionalString(Row, 2)), Token).ConfigureAwait(false);
            return Definitions.SingleOrDefault();
        }
        catch (MySqlException Exception) when (Exception.ErrorCode == MySqlErrorCode.StoredProcedureDoesNotExist)
        {
            return null;
        }
    }

    private async Task<IReadOnlyCollection<MySqlRoutineReference>> ReadOriginalReferencesAsync(DatabaseObject Routine,
        CancellationToken Token)
    {
        var Definition = await ReadCreateRoutineAsync(Routine, Token).ConfigureAwait(false);
        return Definition is { Sql: { } Sql }
            ? MySqlRoutineReferences.Find(Sql, Definition.Mode, Token, IncludesDeclaration: true) : [];
    }

    private async Task AddMySqlReferencesAsync(string Database, IReadOnlyList<MySqlRoutineBody> LocalRoutines,
        IReadOnlyCollection<MySqlRoutineReference> References, StringComparer SchemaComparer, HashSet<RoutineDependency> Entries,
        CancellationToken Token)
    {
        var BySchema = References.GroupBy(Reference => Reference.Schema ?? Database, SchemaComparer).ToArray();
        var Schemas = BySchema.Any(Group => !SchemaComparer.Equals(Group.Key, Database))
            ? await ListSchemasAsync(Token).ConfigureAwait(false) : [];
        foreach (var Group in BySchema)
        {
            bool Local = SchemaComparer.Equals(Group.Key, Database);
            string? Schema = Local ? Database : Schemas.FirstOrDefault(Name => SchemaComparer.Equals(Name, Group.Key));
            if (Schema is null)
            {
                continue;
            }

            foreach (var ByKind in Group.GroupBy(Reference => Reference.RoutineKind))
            {
                var Candidates = ByKind.Key is not { } Kind
                    ? await ListObjectsAsync(Schema, Token).ConfigureAwait(false)
                    : Local ? LocalRoutines.Where(Body => Body.Routine.Kind == Kind).Select(Body => Body.Routine)
                    : await ListRoutinesAsync(Schema, Kind, Token).ConfigureAwait(false);
                var Names = ByKind.Select(Reference => Reference.Name)
                    .ToHashSet(ByKind.Key is null ? SchemaComparer : StringComparer.OrdinalIgnoreCase);
                Entries.UnionWith(Candidates.Where(Item => Names.Contains(Item.Name)).Select(Item => Dependency(Item)));
            }
        }
    }

    private static RoutineDependency Dependency(DatabaseObject Item, bool ReferencedBy = false) =>
        new(Item.Name, Item.Schema, null, null, MySqlStatements.ObjectKeyword(Item.Kind), ReferencedBy);

    private static string RoutineKeyword(DatabaseObjectKind Kind) => Kind is DatabaseObjectKind.Procedure or DatabaseObjectKind.Function
        ? MySqlStatements.ObjectKeyword(Kind) : throw new ArgumentOutOfRangeException(nameof(Kind));

    private sealed record MySqlRoutineSource(string Mode, string? Sql);

    private sealed record MySqlRoutineBody(DatabaseObject Routine, string? Body, string Mode, bool IgnoreTableNameCase);
}
