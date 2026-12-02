using System.Data;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;
using static SqlWorkbay.SqlServer.SqlServerLanguage;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    private const string ScriptableTypes = "'U','V','P','RF','FN','IF','TF'";
    private const string BatchSeparator = "\nGO\n\n";
    private const string TableSettings = """
        SET ANSI_NULLS ON;
        SET ANSI_PADDING ON;
        SET ANSI_WARNINGS ON;
        SET ARITHABORT ON;
        SET CONCAT_NULL_YIELDS_NULL ON;
        SET QUOTED_IDENTIFIER ON;
        SET NUMERIC_ROUNDABORT OFF;
        """;

    internal Task<IReadOnlyList<DatabaseObject>> ListScriptObjectsAsync(string Database, string? Schema, CancellationToken Token) =>
        ReadAsync(Database, $"""
            SELECT s.name, o.name, o.type
            FROM sys.objects AS o JOIN sys.schemas AS s ON s.schema_id = o.schema_id
            WHERE o.type IN ({ScriptableTypes}) AND o.is_ms_shipped = 0 AND (@schema IS NULL OR s.name = @schema);
            """, Command => Command.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = (object?)Schema ?? DBNull.Value,
            Row => new DatabaseObject(Row.GetString(0), Row.GetString(1), ScriptObjectKind(Row.GetString(2)), Database), Token);

    internal async Task<string> ScriptCreateAsync(DatabaseObject Item, CancellationToken Token)
    {
        await using var Connection = SqlServerSession.CreateConnection(OptionsArgument, Item.DatabaseName);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        var Definition = await ReadScriptAsync(Connection, Item, Token).ConfigureAwait(false);
        return string.Join(BatchSeparator, new[] { Definition.Create }.Concat(Definition.ForeignKeys)) + "\n";
    }

    internal async Task<string> ExportSchemaAsync(IReadOnlyList<DatabaseObject> Objects, CancellationToken Token)
    {
        string Database = Objects[0].DatabaseName;
        await using var Connection = SqlServerSession.CreateConnection(OptionsArgument, Database);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        var (References, DependencyNote) = await ReadScriptDependenciesAsync(Connection, Database, Token).ConfigureAwait(false);
        var (Ordered, HasCycle) = SchemaScript.Order(Objects, References);
        var Schemas = Ordered.Select(Item => Item.Schema).Distinct(StringComparer.Ordinal).Where(Schema => Schema != "dbo")
            .Order(StringComparer.Ordinal);
        var Creates = Schemas.Select(Schema =>
            $"IF SCHEMA_ID({UnicodeLiteral(Schema)}) IS NULL EXEC ({UnicodeLiteral("CREATE SCHEMA " + QuoteIdentifier(Schema))});").ToList();
        var ForeignKeys = new List<string>();
        foreach (var Item in Ordered)
        {
            var Definition = await ReadScriptAsync(Connection, Item, Token).ConfigureAwait(false);
            Creates.Add(Definition.Create);
            ForeignKeys.AddRange(Definition.ForeignKeys);
        }
        return SchemaScript.Header(Database) + DependencyNote + (HasCycle ? SchemaScript.CycleNote : "") +
            string.Join(BatchSeparator, Creates.Concat(ForeignKeys)) + "\n";
    }

    private static async Task<(IReadOnlyList<(DatabaseObject, DatabaseObject)> References, string Note)> ReadScriptDependenciesAsync(
        SqlConnection Connection, string Database, CancellationToken Token)
    {
        await using var Command = new SqlCommand($"""
            SELECT source_schema.name, source.name, source.type, target_schema.name, target.name, target.type
            FROM sys.sql_expression_dependencies AS d
            JOIN sys.objects AS owner ON owner.object_id = d.referencing_id
            JOIN sys.objects AS source ON source.object_id =
                CASE WHEN owner.type IN ('C','D') THEN owner.parent_object_id ELSE owner.object_id END
            JOIN sys.schemas AS source_schema ON source_schema.schema_id = source.schema_id
            JOIN sys.objects AS target ON target.object_id = d.referenced_id
            JOIN sys.schemas AS target_schema ON target_schema.schema_id = target.schema_id
            WHERE source.type IN ({ScriptableTypes}) AND target.type IN ({ScriptableTypes});
            """, Connection) { CommandTimeout = 10 };
        try
        {
            var References = await ReadCommandAsync(Command, Row =>
                (new DatabaseObject(Row.GetString(0), Row.GetString(1), ScriptObjectKind(Row.GetString(2)), Database),
                    new DatabaseObject(Row.GetString(3), Row.GetString(4), ScriptObjectKind(Row.GetString(5)), Database)),
                Token).ConfigureAwait(false);
            return (References, "");
        }
        catch (SqlException Error) when (Error.Number is 229 or 297 or 300)
        {
            return ([], "-- Database dependency metadata is unavailable to this account. Review the creation order.\n\n");
        }
    }

    private static DatabaseObjectKind ScriptObjectKind(string Type) => Type.TrimEnd() switch
    {
        "U" => DatabaseObjectKind.Table,
        "V" => DatabaseObjectKind.View,
        "P" or "RF" => DatabaseObjectKind.Procedure,
        _ => DatabaseObjectKind.Function
    };

    private static async Task<ObjectScript> ReadScriptAsync(SqlConnection Connection, DatabaseObject Item, CancellationToken Token)
    {
        if (Item.Kind == DatabaseObjectKind.Table)
        {
            return await ReadTableScriptAsync(Connection, Item, Token).ConfigureAwait(false);
        }

        await using var Command = new SqlCommand($"""
            SELECT m.definition, m.uses_ansi_nulls, m.uses_quoted_identifier,
                CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM sys.indexes AS i WHERE i.object_id = o.object_id AND i.index_id > 0) THEN 1 ELSE 0 END)
            FROM sys.objects AS o JOIN sys.schemas AS s ON s.schema_id = o.schema_id
            JOIN sys.sql_modules AS m ON m.object_id = o.object_id
            WHERE s.name = @schema AND o.name = @name AND o.type IN ({ScriptableTypes});
            """, Connection) { CommandTimeout = 10 };
        AddObjectParameters(Command, Item);
        var Modules = await ReadCommandAsync(Command, Row =>
            (Sql: OptionalString(Row, 0), Ansi: Row.GetBoolean(1), Quoted: Row.GetBoolean(2), Indexed: Row.GetBoolean(3)), Token).ConfigureAwait(false);
        string Name = QualifiedName(Item with { Database = null });
        if (Modules.Count == 0 || Modules[0].Sql is not { } Body)
        {
            throw new InvalidOperationException($"The definition of {Name} is unavailable. It may be encrypted or require VIEW DEFINITION.");
        }
        var Module = Modules[0];
        if (Module.Indexed)
        {
            throw new InvalidOperationException($"{Name} is an indexed view. Scripting indexed views is unavailable.");
        }
        string Sql = ScriptModule(Item, Body, Module.Ansi, Module.Quoted, Create: true) ??
            throw new InvalidOperationException($"The declaration of {Name} could not be converted to CREATE.");
        return new ObjectScript(Sql.TrimEnd(), []);
    }

    private sealed record ObjectScript(string Create, IReadOnlyList<string> ForeignKeys);
}
