using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    private const string ProcedureTypes = "'P', 'PC', 'RF', 'X'";
    private const string FunctionTypes = "'FN', 'IF', 'TF', 'FS', 'FT'";

    public Task<IReadOnlyList<DatabaseObject>> ListRoutinesAsync(string database, string schema, DatabaseObjectKind kind,
        CancellationToken token) =>
        ReadAsync(database, $"""
            SELECT s.name, o.name
            FROM sys.objects AS o JOIN sys.schemas AS s ON o.schema_id = s.schema_id
            WHERE s.name = @schema AND o.type IN ({RoutineTypes(kind)}) AND o.is_ms_shipped = 0
            ORDER BY o.name;
            """, command => command.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = schema,
            row => new DatabaseObject(row.GetString(0), row.GetString(1), kind, database), token);

    public async Task<RoutineDefinition> ReadRoutineDefinitionAsync(DatabaseObject routine, bool scriptChanges,
        CancellationToken token)
    {
        var definitions = await ReadAsync(routine.DatabaseName, $"""
            SELECT m.definition, m.uses_ansi_nulls, m.uses_quoted_identifier, o.type
            FROM sys.objects AS o JOIN sys.schemas AS s ON o.schema_id = s.schema_id
            LEFT JOIN sys.sql_modules AS m ON m.object_id = o.object_id
            WHERE s.name = @schema AND o.name = @name AND o.type IN ({RoutineTypes(routine.Kind)});
            """, command => AddObjectParameters(command, routine),
            row => (Sql: OptionalString(row, 0), AnsiNulls: !row.IsDBNull(1) && row.GetBoolean(1),
                QuotedIdentifier: !row.IsDBNull(2) && row.GetBoolean(2), Type: row.GetString(3).TrimEnd()),
            token).ConfigureAwait(false);
        if (definitions.Count == 0)
        {
            return new RoutineDefinition(null, "The routine is no longer visible. Refresh Object Explorer to reload it.");
        }

        var definition = definitions[0];
        if (definition.Sql is null)
        {
            string note = definition.Type is "PC" or "X" or "FS" or "FT"
                ? "This routine is implemented outside T-SQL and has no SQL body."
                : "SQL Server did not return the definition. It may be encrypted or require VIEW DEFINITION.";
            return new RoutineDefinition(null, note);
        }
        if (!scriptChanges)
        {
            return new RoutineDefinition(definition.Sql);
        }

        string? script = ScriptRoutineChange(routine, definition.Sql, definition.AnsiNulls, definition.QuotedIdentifier);
        return script is not null ? new RoutineDefinition(script) :
            new RoutineDefinition(null, "The declaration could not be converted to an ALTER script. Use View Definition to read the saved SQL.");
    }

    public async Task<RoutineDependencies> ReadRoutineDependenciesAsync(DatabaseObject routine, CancellationToken token)
    {
        try
        {
            var dependencies = await ReadAsync(routine.DatabaseName, $"""
                DECLARE @routine_id int = (
                    SELECT o.object_id FROM sys.objects AS o JOIN sys.schemas AS s ON o.schema_id = s.schema_id
                    WHERE s.name = @schema AND o.name = @name AND o.type IN ({RoutineTypes(routine.Kind)})
                );
                SELECT d.referenced_entity_name, COALESCE(d.referenced_schema_name, target_schema.name),
                    COALESCE(d.referenced_database_name, DB_NAME()), d.referenced_server_name,
                    CASE WHEN target.type_desc IS NOT NULL THEN target.type_desc
                         WHEN d.is_caller_dependent = 1 THEN N'CALLER DEPENDENT'
                         WHEN d.is_ambiguous = 1 THEN N'AMBIGUOUS'
                         ELSE d.referenced_class_desc END,
                    CAST(0 AS bit) AS referenced_by
                FROM sys.sql_expression_dependencies AS d
                LEFT JOIN sys.objects AS target ON d.referenced_class = 1 AND target.object_id = d.referenced_id
                LEFT JOIN sys.schemas AS target_schema ON target_schema.schema_id = target.schema_id
                WHERE d.referencing_id = @routine_id
                UNION
                SELECT source.name, source_schema.name, DB_NAME(), NULL, source.type_desc, CAST(1 AS bit)
                FROM sys.sql_expression_dependencies AS d
                JOIN sys.objects AS source ON source.object_id = d.referencing_id
                JOIN sys.schemas AS source_schema ON source_schema.schema_id = source.schema_id
                WHERE d.referenced_class = 1 AND d.referenced_id = @routine_id
                ORDER BY referenced_by, 4, 3, 2, 1;
                """, command => AddObjectParameters(command, routine),
                row => new RoutineDependency(row.GetString(0), OptionalString(row, 1), OptionalString(row, 2),
                    OptionalString(row, 3), row.GetString(4).Replace('_', ' '), row.GetBoolean(5)), token).ConfigureAwait(false);
            return new RoutineDependencies(dependencies,
                "SQL Server reports recorded references. Referenced by covers this database. Dynamic SQL can be missed.");
        }
        catch (SqlException exception) when (exception.Number is 229 or 297 or 300)
        {
            return new RoutineDependencies([], "Reading dependencies requires VIEW DEFINITION on this database and SELECT on sys.sql_expression_dependencies.");
        }
    }

    private static string RoutineTypes(DatabaseObjectKind kind) => kind switch
    {
        DatabaseObjectKind.Procedure => ProcedureTypes,
        DatabaseObjectKind.Function => FunctionTypes,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string? ScriptRoutineChange(DatabaseObject routine, string definition, bool ansiNulls, bool quotedIdentifier)
    {
        var parser = new TSql170Parser(quotedIdentifier);
        var parsed = parser.Parse(new StringReader(definition), out var errors);
        if (errors.Count != 0 || parsed is not TSqlScript { Batches: [{ Statements: [var statement] }] })
        {
            return null;
        }
        var name = statement switch
        {
            ProcedureStatementBody procedure when routine.Kind == DatabaseObjectKind.Procedure => procedure.ProcedureReference.Name,
            FunctionStatementBody function when routine.Kind == DatabaseObjectKind.Function => function.Name,
            _ => null
        };
        if (name is null)
        {
            return null;
        }

        var tokens = statement.ScriptTokenStream;
        var verb = tokens[statement.FirstTokenIndex];
        var declaration = tokens.Skip(statement.FirstTokenIndex + 1).Take(name.FirstTokenIndex - statement.FirstTokenIndex - 1)
            .FirstOrDefault(token => token.TokenType is TSqlTokenType.Procedure or TSqlTokenType.Proc or TSqlTokenType.Function);
        if (declaration is null)
        {
            return null;
        }
        string target = SqlServerLanguage.QualifiedName(routine with { Database = null });
        return $"""
            USE {SqlServerLanguage.QuoteIdentifier(routine.DatabaseName)};
            GO
            SET ANSI_NULLS {(ansiNulls ? "ON" : "OFF")};
            SET QUOTED_IDENTIFIER {(quotedIdentifier ? "ON" : "OFF")};
            GO
            {definition[..verb.Offset]}ALTER {definition[declaration.Offset..name.StartOffset]}{target}{definition[(name.StartOffset + name.FragmentLength)..]}
            """;
    }
}
