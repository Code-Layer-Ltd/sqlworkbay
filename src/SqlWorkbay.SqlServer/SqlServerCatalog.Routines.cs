using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    private const string ProcedureTypes = "'P', 'PC', 'RF', 'X'";
    private const string FunctionTypes = "'FN', 'IF', 'TF', 'FS', 'FT'";

    public Task<IReadOnlyList<DatabaseObject>> ListRoutinesAsync(string Database, string Schema, DatabaseObjectKind Kind,
        CancellationToken Token) =>
        ReadAsync(Database, $"""
            SELECT s.name, o.name
            FROM sys.objects AS o JOIN sys.schemas AS s ON o.schema_id = s.schema_id
            WHERE s.name = @schema AND o.type IN ({RoutineTypes(Kind)}) AND o.is_ms_shipped = 0
            ORDER BY o.name;
            """, Command => Command.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = Schema,
            Row => new DatabaseObject(Row.GetString(0), Row.GetString(1), Kind, Database), Token);

    internal Task<IReadOnlyList<DatabaseObject>> ListDatabaseRoutinesAsync(string Database, CancellationToken Token) =>
        ReadAsync(Database, $"""
            SELECT s.name, o.name, CAST(CASE WHEN o.type IN ({ProcedureTypes}) THEN 1 ELSE 0 END AS bit)
            FROM sys.objects AS o JOIN sys.schemas AS s ON o.schema_id = s.schema_id
            WHERE o.type IN ({ProcedureTypes}, {FunctionTypes}) AND o.is_ms_shipped = 0
            ORDER BY s.name, o.name;
            """, null, Row => new DatabaseObject(Row.GetString(0), Row.GetString(1),
                Row.GetBoolean(2) ? DatabaseObjectKind.Procedure : DatabaseObjectKind.Function, Database), Token);

    public async Task<RoutineDefinition> ReadRoutineDefinitionAsync(DatabaseObject Routine, bool ScriptChanges,
        CancellationToken Token)
    {
        var Definitions = await ReadAsync(Routine.DatabaseName, $"""
            SELECT m.definition, m.uses_ansi_nulls, m.uses_quoted_identifier, o.type
            FROM sys.objects AS o JOIN sys.schemas AS s ON o.schema_id = s.schema_id
            LEFT JOIN sys.sql_modules AS m ON m.object_id = o.object_id
            WHERE s.name = @schema AND o.name = @name AND o.type IN ({RoutineTypes(Routine.Kind)});
            """, Command => AddObjectParameters(Command, Routine),
            Row => (Sql: OptionalString(Row, 0), AnsiNulls: !Row.IsDBNull(1) && Row.GetBoolean(1),
                QuotedIdentifier: !Row.IsDBNull(2) && Row.GetBoolean(2), Type: Row.GetString(3).TrimEnd()),
            Token).ConfigureAwait(false);
        if (Definitions.Count == 0)
        {
            return new RoutineDefinition(null, "The routine is no longer visible. Refresh Object Explorer to reload it.");
        }

        var Definition = Definitions[0];
        if (Definition.Sql is null)
        {
            string Note = Definition.Type is "PC" or "X" or "FS" or "FT"
                ? "This routine is implemented outside T-SQL and has no SQL body."
                : "SQL Server did not return the definition. It may be encrypted or require VIEW DEFINITION.";
            return new RoutineDefinition(null, Note);
        }
        if (!ScriptChanges)
        {
            return new RoutineDefinition(Definition.Sql);
        }

        string? Script = ScriptRoutineChange(Routine, Definition.Sql, Definition.AnsiNulls, Definition.QuotedIdentifier);
        return Script is not null ? new RoutineDefinition(Script) :
            new RoutineDefinition(null, "The declaration could not be converted to an ALTER script. Use View Definition to read the saved SQL.");
    }

    public async Task<RoutineDependencies> ReadRoutineDependenciesAsync(DatabaseObject Routine, CancellationToken Token)
    {
        try
        {
            var Dependencies = await ReadAsync(Routine.DatabaseName, $"""
                DECLARE @routine_id int = (
                    SELECT o.object_id FROM sys.objects AS o JOIN sys.schemas AS s ON o.schema_id = s.schema_id
                    WHERE s.name = @schema AND o.name = @name AND o.type IN ({RoutineTypes(Routine.Kind)})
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
                """, Command => AddObjectParameters(Command, Routine),
                Row => new RoutineDependency(Row.GetString(0), OptionalString(Row, 1), OptionalString(Row, 2),
                    OptionalString(Row, 3), Row.GetString(4).Replace('_', ' '), Row.GetBoolean(5)), Token).ConfigureAwait(false);
            return new RoutineDependencies(Dependencies,
                "SQL Server reports recorded references. Referenced by covers this database. Dynamic SQL can be missed.");
        }
        catch (SqlException Exception) when (Exception.Number is 229 or 297 or 300)
        {
            return new RoutineDependencies([], "Reading dependencies requires VIEW DEFINITION on this database and SELECT on sys.sql_expression_dependencies.");
        }
    }

    private static string RoutineTypes(DatabaseObjectKind Kind) => Kind switch
    {
        DatabaseObjectKind.Procedure => ProcedureTypes,
        DatabaseObjectKind.Function => FunctionTypes,
        _ => throw new ArgumentOutOfRangeException(nameof(Kind))
    };

    private static string? ScriptRoutineChange(DatabaseObject Routine, string Definition, bool AnsiNulls, bool QuotedIdentifier) =>
        ScriptModule(Routine, Definition, AnsiNulls, QuotedIdentifier, Create: false);

    private static string? ScriptModule(DatabaseObject Item, string Definition, bool AnsiNulls, bool QuotedIdentifier, bool Create)
    {
        var Parser = new TSql170Parser(QuotedIdentifier);
        var Parsed = Parser.Parse(new StringReader(Definition), out var Errors);
        if (Errors.Count != 0 || Parsed is not TSqlScript { Batches: [{ Statements: [var Statement] }] })
        {
            return null;
        }
        var Name = Statement switch
        {
            ProcedureStatementBody Procedure when Item.Kind == DatabaseObjectKind.Procedure => Procedure.ProcedureReference.Name,
            FunctionStatementBody Function when Item.Kind == DatabaseObjectKind.Function => Function.Name,
            ViewStatementBody View when Item.Kind == DatabaseObjectKind.View => View.SchemaObjectName,
            _ => null
        };
        if (Name is null)
        {
            return null;
        }

        var Tokens = Statement.ScriptTokenStream;
        var Verb = Tokens[Statement.FirstTokenIndex];
        var Declaration = Tokens.Skip(Statement.FirstTokenIndex + 1).Take(Name.FirstTokenIndex - Statement.FirstTokenIndex - 1)
            .FirstOrDefault(Token => Token.TokenType is TSqlTokenType.Procedure or TSqlTokenType.Proc or TSqlTokenType.Function or TSqlTokenType.View);
        if (Declaration is null)
        {
            return null;
        }
        string Target = SqlServerLanguage.QualifiedName(Item with { Database = null });
        string Context = Create ? "" : $"USE {SqlServerLanguage.QuoteIdentifier(Item.DatabaseName)};\nGO\n";
        string Action = Create ? "CREATE" : "ALTER";
        return Context + $"""
            SET ANSI_NULLS {(AnsiNulls ? "ON" : "OFF")};
            SET QUOTED_IDENTIFIER {(QuotedIdentifier ? "ON" : "OFF")};
            GO
            {Definition[..Verb.Offset]}{Action} {Definition[Declaration.Offset..Name.StartOffset]}{Target}{Definition[(Name.StartOffset + Name.FragmentLength)..]}
            """;
    }
}
