using MySqlConnector;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog
{
    internal async Task<IReadOnlyList<DatabaseObject>> ListScriptObjectsAsync(string Database, CancellationToken Token)
    {
        var Objects = ReadMetadataAsync("""
            SELECT TABLE_NAME, TABLE_TYPE
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = ?schema AND CAST(TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
              AND TABLE_TYPE IN ('BASE TABLE', 'VIEW', 'SYSTEM VERSIONED')
            """, Command => Command.Parameters.AddWithValue("schema", Database),
            Row => new DatabaseObject(Database, Row.GetString(0), Row.GetString(1) == "VIEW"
                ? DatabaseObjectKind.View : DatabaseObjectKind.Table), Token);
        var Procedures = ListRoutinesAsync(Database, DatabaseObjectKind.Procedure, Token);
        var Functions = ListRoutinesAsync(Database, DatabaseObjectKind.Function, Token);
        await Task.WhenAll(Objects, Procedures, Functions).ConfigureAwait(false);
        return [.. await Objects.ConfigureAwait(false), .. await Procedures.ConfigureAwait(false), .. await Functions.ConfigureAwait(false)];
    }

    internal async Task<string> ScriptCreateAsync(DatabaseObject Item, CancellationToken Token)
    {
        await using var Connection = MySqlSession.CreateConnection(Options, TargetDatabase: Item.DatabaseName);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        var Source = await ReadScriptSourceAsync(Connection, Item, "", Token).ConfigureAwait(false);
        return FormatCreate(Source, File: false);
    }

    internal async Task<string> ExportSchemaAsync(IReadOnlyList<DatabaseObject> Objects, CancellationToken Token)
    {
        string Database = Objects[0].DatabaseName;
        await using var Connection = MySqlSession.CreateConnection(Options, TargetDatabase: Database);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        string Mode = await ReadSqlModeAsync(Connection, Token).ConfigureAwait(false);
        var Sources = new Dictionary<DatabaseObject, ScriptSource>();
        var ForeignKeys = new List<string>();
        var References = new List<(DatabaseObject, DatabaseObject)>();
        var Routines = Objects.Where(Item => Item.Kind is DatabaseObjectKind.Procedure or DatabaseObjectKind.Function)
            .ToLookup(Item => Item.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var Item in Objects)
        {
            var Source = await ReadScriptSourceAsync(Connection, Item, Mode, Token).ConfigureAwait(false);
            if (Item.Kind == DatabaseObjectKind.Table)
            {
                var (Create, Keys) = MySqlTableDesign.SplitForeignKeys(Item, Source.Sql, Source.Mode);
                ForeignKeys.AddRange(Keys);
                Source = Source with { Sql = Create };
            }
            else
            {
                var Matches = MySqlRoutineReferences.Find(Source.Sql, Source.Mode, Token, IncludesDeclaration: Source.IsRoutine);
                foreach (var Match in Matches)
                {
                    if (Match.Schema is not null && !string.Equals(Match.Schema, Database, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (Match.RoutineKind is { } Kind)
                    {
                        References.AddRange(Routines[Match.Name].Where(Routine => Routine.Kind == Kind).Select(Routine => (Item, Routine)));
                    }
                    else
                    {
                        References.Add((Item, new DatabaseObject(Database, Match.Name, DatabaseObjectKind.View)));
                    }
                }
            }
            Sources.Add(Item, Source);
        }

        var (Ordered, HasCycle) = SchemaScript.Order(Objects, References);
        string Header = SchemaScript.Header(Database) +
            "-- View and routine bodies retain their original names, schema references, and definers.\n" +
            (Sources.Values.Any(Source => Source.IsRoutine) ? "-- Run this file with a MySQL or MariaDB client that supports DELIMITER.\n" : "") + "\n" +
            (HasCycle ? SchemaScript.CycleNote : "");
        return Header + string.Join("\n\n", Ordered.Select(Item => FormatCreate(Sources[Item], File: true)).Concat(ForeignKeys)) + "\n";
    }

    private static async Task<ScriptSource> ReadScriptSourceAsync(MySqlConnection Connection, DatabaseObject Item,
        string Mode, CancellationToken Token)
    {
        string Name = MySqlStatements.QualifiedName(Item.Schema, Item.Name);
        bool IsRoutine = Item.Kind is DatabaseObjectKind.Procedure or DatabaseObjectKind.Function;
        string Kind = Item.Kind switch
        {
            DatabaseObjectKind.Table => "TABLE",
            DatabaseObjectKind.View => "VIEW",
            _ => RoutineKeyword(Item.Kind)
        };
        int DefinitionColumn = IsRoutine ? 2 : 1;
        await using var Command = new MySqlCommand($"SHOW CREATE {Kind} {Name}", Connection) { CommandTimeout = 10 };
        await using var Reader = await Command.ExecuteReaderAsync(Token).ConfigureAwait(false);
        if (await Reader.ReadAsync(Token).ConfigureAwait(false) &&
            Reader.GetName(DefinitionColumn).Equals($"Create {Kind}", StringComparison.OrdinalIgnoreCase) &&
            !await Reader.IsDBNullAsync(DefinitionColumn, Token).ConfigureAwait(false))
        {
            return new ScriptSource(Reader.GetString(DefinitionColumn), IsRoutine ? Reader.GetString(1) : Mode, IsRoutine);
        }
        throw new InvalidOperationException($"The {Kind.ToLowerInvariant()} definition of {Name} is unavailable.");
    }

    private static string FormatCreate(ScriptSource Source, bool File)
    {
        string Sql = Source.Sql.TrimEnd();
        if (!Source.IsRoutine)
        {
            return Sql.EndsWith(';') ? Sql : Sql + ";";
        }

        string Mode = Source.Mode.Replace("'", "''", StringComparison.Ordinal);
        string Prefix = $"SET @sqlworkbay_saved_sql_mode = @@SESSION.sql_mode;\nSET SESSION sql_mode = '{Mode}';\n\n";
        const string Restore = "\n\nSET SESSION sql_mode = @sqlworkbay_saved_sql_mode;";
        if (!File)
        {
            return Prefix + Sql + "\n;" + Restore;
        }
        string Delimiter = "//";
        while (Sql.Contains(Delimiter, StringComparison.Ordinal))
        {
            Delimiter += "/";
        }
        return Prefix + $"DELIMITER {Delimiter}\n{Sql}\n{Delimiter}\nDELIMITER ;" + Restore;
    }

    private sealed record ScriptSource(string Sql, string Mode, bool IsRoutine);
}
