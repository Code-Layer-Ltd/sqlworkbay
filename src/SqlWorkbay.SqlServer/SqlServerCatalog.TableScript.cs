using System.Data;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;
using static SqlWorkbay.SqlServer.SqlServerLanguage;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    private static async Task<ObjectScript> ReadTableScriptAsync(SqlConnection Connection, DatabaseObject Item, CancellationToken Token)
    {
        string Name = QualifiedName(Item with { Database = null });
        await using var ColumnsCommand = new SqlCommand(ColumnsSql + " AND o.type = 'U' ORDER BY c.column_id;", Connection) { CommandTimeout = 10 };
        AddObjectParameters(ColumnsCommand, Item);
        var Columns = await ReadCommandAsync(ColumnsCommand, ReadColumn, Token).ConfigureAwait(false);
        if (Columns.Count == 0)
        {
            throw new InvalidOperationException($"The table definition of {Name} is unavailable.");
        }

        int Id = Columns[0].ObjectId;
        if (Columns.Any(Column => Column.Generated != 0 || Column.Hidden || Column.Encrypted || Column.Sparse ||
                Column.XmlCollection != 0 || Column.Type == "vector" || (Column.Computed && Column.ComputedExpression is null) ||
                (Column.DefaultName is not null && Column.DefaultExpression is null)) ||
            await HasUnsupportedTableFeaturesAsync(Connection, Id, Token).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"{Name} uses table, column, index, or storage features that require a hand-written script.");
        }

        var Keys = await ReadKeyScriptsAsync(Connection, Id, Token).ConfigureAwait(false);
        var Checks = await ReadCheckScriptsAsync(Connection, Id, Name, Token).ConfigureAwait(false);
        var (Indexes, Unsupported) = await ReadIndexesAsync(Connection, Id, Token).ConfigureAwait(false);
        if (Unsupported.Count > 0)
        {
            throw new InvalidOperationException($"{Name} has indexes that require a hand-written script: {string.Join(", ", Unsupported)}.");
        }

        string Create = $"CREATE TABLE {Name} (\n    {string.Join(",\n    ", Columns.Select(ScriptColumn).Concat(Keys.Select(Key => Key.Definition)))}\n);";
        var Statements = new[] { TableSettings, Create }.Concat(Checks)
            .Concat(Indexes.Select(Index => SqlServerTableDesign.CreateIndex(Name, Index)));
        var ForeignKeys = await ReadForeignKeyScriptsAsync(Connection, Id, Name, Token).ConfigureAwait(false);
        return new ObjectScript(string.Join(BatchSeparator, Statements), ForeignKeys);
    }

    private static async Task<bool> HasUnsupportedTableFeaturesAsync(SqlConnection Connection, int Id, CancellationToken Token)
    {
        await using var Command = TableScriptCommand(Connection, Id, """
            SELECT 1
            FROM sys.tables AS t
            WHERE t.object_id = @object AND (t.is_memory_optimized = 1 OR t.is_filetable = 1 OR t.temporal_type <> 0 OR
                t.ledger_type <> 0 OR t.is_node = 1 OR t.is_edge = 1 OR t.filestream_data_space_id <> 0 OR
                EXISTS (SELECT 1 FROM sys.columns AS c WHERE c.object_id = t.object_id AND
                    (c.is_column_set = 1 OR c.is_rowguidcol = 1 OR c.is_masked = 1 OR c.rule_object_id <> 0 OR
                     (c.default_object_id <> 0 AND NOT EXISTS
                         (SELECT 1 FROM sys.default_constraints AS d WHERE d.object_id = c.default_object_id)))) OR
                EXISTS (SELECT 1 FROM sys.identity_columns AS c WHERE c.object_id = t.object_id AND c.is_not_for_replication = 1) OR
                EXISTS (SELECT 1 FROM sys.indexes AS i LEFT JOIN sys.data_spaces AS ds ON ds.data_space_id = i.data_space_id
                        WHERE i.object_id = t.object_id AND i.is_hypothetical = 0 AND
                        (i.type NOT IN (0, 1, 2, 4) OR ds.type = 'PS' OR
                         ((i.is_primary_key = 1 OR i.is_unique_constraint = 1 OR i.index_id = 0) AND ds.is_default = 0))) OR
                EXISTS (SELECT 1 FROM sys.partitions AS p WHERE p.object_id = t.object_id AND p.data_compression <> 0));
            """);
        return await Command.ExecuteScalarAsync(Token).ConfigureAwait(false) is 1;
    }

    private static string ScriptColumn(SqlServerColumn Column)
    {
        string Name = QuoteIdentifier(Column.Name);
        if (Column.Computed)
        {
            return $"{Name} AS {Column.ComputedExpression}" + (Column.Persisted ? Column.Nullable ? " PERSISTED" : " PERSISTED NOT NULL" : "");
        }
        string Collation = Column.Collation is { } CollationName ? " COLLATE " + CollationName : "";
        string Identity = Column.Identity ? $" IDENTITY({Column.Seed},{Column.Increment})" : "";
        string Nullability = Column.Nullable ? " NULL" : " NOT NULL";
        string Default = Column.DefaultExpression is { } Expression && Column.DefaultName is { } Constraint
            ? $" CONSTRAINT {QuoteIdentifier(Constraint)} DEFAULT {Expression}" : "";
        return $"{Name} {Column.TypeDeclaration}{Collation}{Identity}{Nullability}{Default}";
    }

    private static async Task<IReadOnlyList<(string Name, string Definition)>> ReadKeyScriptsAsync(SqlConnection Connection, int Id, CancellationToken Token)
    {
        await using var Command = TableScriptCommand(Connection, Id, """
            SELECT k.name, k.type, i.type_desc, c.name, ic.is_descending_key,
                i.fill_factor, i.is_padded, i.ignore_dup_key, i.allow_row_locks, i.allow_page_locks, i.optimize_for_sequential_key
            FROM sys.key_constraints AS k
            JOIN sys.indexes AS i ON i.object_id = k.parent_object_id AND i.index_id = k.unique_index_id
            JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE k.parent_object_id = @object AND ic.key_ordinal > 0
            ORDER BY k.name, ic.key_ordinal;
            """);
        var Rows = await ReadCommandAsync(Command, Row =>
            (Name: Row.GetString(0), Kind: Row.GetString(1).TrimEnd() == "PK" ? "PRIMARY KEY" : "UNIQUE",
                Type: Row.GetString(2), Column: QuoteIdentifier(Row.GetString(3)) + (Row.GetBoolean(4) ? " DESC" : ""),
                Options: IndexOptions(Row.GetByte(5), Row.GetBoolean(6), Row.GetBoolean(7), Row.GetBoolean(8), Row.GetBoolean(9), Row.GetBoolean(10))),
            Token).ConfigureAwait(false);
        return Rows.GroupBy(Row => Row.Name, StringComparer.Ordinal).Select(Group =>
        {
            var Key = Group.First();
            return (Key.Name, $"CONSTRAINT {QuoteIdentifier(Key.Name)} {Key.Kind} {Key.Type} ({string.Join(", ", Group.Select(Row => Row.Column))}){Key.Options}");
        }).ToArray();
    }

    private static async Task<IReadOnlyList<string>> ReadCheckScriptsAsync(SqlConnection Connection, int Id, string Table, CancellationToken Token)
    {
        await using var Command = TableScriptCommand(Connection, Id, """
            SELECT name, definition, is_disabled, is_not_trusted, is_not_for_replication
            FROM sys.check_constraints WHERE parent_object_id = @object ORDER BY name;
            """);
        return await ReadCommandAsync(Command, Row =>
        {
            string Name = QuoteIdentifier(Row.GetString(0));
            string Definition = OptionalString(Row, 1) ?? throw new InvalidOperationException($"The definition of {Table}.{Name} is unavailable.");
            string Replication = Row.GetBoolean(4) ? " NOT FOR REPLICATION" : "";
            return ScriptConstraint(Table, Name, $"CHECK{Replication} {Definition}", Row.GetBoolean(2), Row.GetBoolean(3));
        }, Token).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<string>> ReadForeignKeyScriptsAsync(SqlConnection Connection, int Id, string Table, CancellationToken Token)
    {
        await using var Command = TableScriptCommand(Connection, Id, """
            SELECT fk.name, c.name, rs.name, r.name, rc.name, fk.delete_referential_action_desc, fk.update_referential_action_desc,
                fk.is_disabled, fk.is_not_trusted, fk.is_not_for_replication
            FROM sys.foreign_keys AS fk
            JOIN sys.foreign_key_columns AS fc ON fc.constraint_object_id = fk.object_id
            JOIN sys.columns AS c ON c.object_id = fc.parent_object_id AND c.column_id = fc.parent_column_id
            LEFT JOIN sys.objects AS r ON r.object_id = fc.referenced_object_id
            LEFT JOIN sys.schemas AS rs ON rs.schema_id = r.schema_id
            LEFT JOIN sys.columns AS rc ON rc.object_id = fc.referenced_object_id AND rc.column_id = fc.referenced_column_id
            WHERE fk.parent_object_id = @object
            ORDER BY fk.name, fc.constraint_column_id;
            """);
        var Keys = await ReadCommandAsync(Command, Row =>
        {
            string Name = QuoteIdentifier(Row.GetString(0));
            if (Row.IsDBNull(2) || Row.IsDBNull(3) || Row.IsDBNull(4))
            {
                throw new InvalidOperationException($"The referenced table and columns for {Table}.{Name} are unavailable.");
            }
            return (Name, Column: QuoteIdentifier(Row.GetString(1)), Target: QuoteIdentifier(Row.GetString(2)) + "." + QuoteIdentifier(Row.GetString(3)),
                TargetColumn: QuoteIdentifier(Row.GetString(4)), Delete: Row.GetString(5).Replace('_', ' '),
                Update: Row.GetString(6).Replace('_', ' '), Disabled: Row.GetBoolean(7), Untrusted: Row.GetBoolean(8),
                Replication: Row.GetBoolean(9));
        }, Token).ConfigureAwait(false);
        return Keys.GroupBy(Key => Key.Name, StringComparer.Ordinal).Select(Group =>
        {
            var Key = Group.First();
            string Source = string.Join(", ", Group.Select(Part => Part.Column));
            string Target = string.Join(", ", Group.Select(Part => Part.TargetColumn));
            string Replication = Key.Replication ? " NOT FOR REPLICATION" : "";
            string Definition = $"FOREIGN KEY ({Source}) REFERENCES {Key.Target} ({Target}) ON DELETE {Key.Delete} ON UPDATE {Key.Update}{Replication}";
            return ScriptConstraint(Table, Key.Name, Definition, Key.Disabled, Key.Untrusted);
        }).ToArray();
    }

    private static string ScriptConstraint(string Table, string Name, string Definition, bool Disabled, bool Untrusted)
    {
        string Check = Disabled || Untrusted ? "NOCHECK" : "CHECK";
        string Create = $"ALTER TABLE {Table} WITH {Check} ADD CONSTRAINT {Name} {Definition};";
        return Disabled ? Create + $"\nALTER TABLE {Table} NOCHECK CONSTRAINT {Name};" : Create;
    }

    private static SqlCommand TableScriptCommand(SqlConnection Connection, int Id, string Sql)
    {
        var Command = new SqlCommand(Sql, Connection) { CommandTimeout = 10 };
        Command.Parameters.Add("@object", SqlDbType.Int).Value = Id;
        return Command;
    }
}
