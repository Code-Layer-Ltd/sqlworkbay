using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;
using static SqlWorkbay.SqlServer.SqlServerLanguage;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    public async Task<ITableDesign> ReadNewTableDesignAsync(string database, string? schema, CancellationToken token)
    {
        await using var connection = SqlServerSession.CreateConnection(options, database);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = new SqlCommand("SELECT SCHEMA_NAME();", connection) { CommandTimeout = 10 };
        schema ??= await command.ExecuteScalarAsync(token).ConfigureAwait(false) as string ?? "dbo";
        var design = new SqlServerTableDesign(new DatabaseObject(schema, "", DatabaseObjectKind.Table, database), [], [], false);
        if (connection.ServerVersion.StartsWith("17.", StringComparison.Ordinal))
        {
            design.Enable2025Types();
        }
        return design;
    }

    public async Task<ITableDesign> ReadTableDesignAsync(DatabaseObject table, CancellationToken token)
    {
        await using var connection = SqlServerSession.CreateConnection(options, table.DatabaseName);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var columnsCommand = new SqlCommand(ColumnsSql + " AND o.type = 'U' ORDER BY c.column_id;", connection) { CommandTimeout = 10 };
        AddObjectParameters(columnsCommand, table);
        var columns = await ReadCommandAsync(columnsCommand, ReadColumn, token).ConfigureAwait(false);
        if (columns.Count == 0)
        {
            throw new InvalidOperationException("The table definition is unavailable to this account.");
        }

        using var readOnlyCommand = new SqlCommand("""
            SELECT CONVERT(bit, CASE WHEN is_memory_optimized = 1 OR is_filetable = 1 OR temporal_type <> 0 OR
                ledger_type <> 0 OR is_node = 1 OR is_edge = 1 THEN 1 ELSE 0 END)
            FROM sys.tables WHERE object_id = @object;
            """, connection) { CommandTimeout = 10 };
        int id = columns[0].ObjectId;
        readOnlyCommand.Parameters.Add("@object", System.Data.SqlDbType.Int).Value = id;
        bool readOnlyTable = await readOnlyCommand.ExecuteScalarAsync(token).ConfigureAwait(false) is true;
        var (indexes, unsupported) = await ReadIndexesAsync(connection, id, token).ConfigureAwait(false);
        var design = new SqlServerTableDesign(table, columns, indexes, readOnlyTable, unsupported);
        if (connection.ServerVersion.StartsWith("17.", StringComparison.Ordinal))
        {
            design.Enable2025Types();
        }
        return design;
    }

    private static async Task<(IReadOnlyList<DesignIndex>, HashSet<string>)> ReadIndexesAsync(SqlConnection connection, int table, CancellationToken token)
    {
        using var command = new SqlCommand("""
            SELECT i.index_id, i.name, i.type, i.type_desc, i.is_unique, i.filter_definition, i.has_filter, i.is_disabled,
                ix.key_ordinal, ix.is_descending_key, ix.is_included_column, c.name,
                tess.tessellation_scheme, tess.bounding_box_xmin, tess.bounding_box_ymin, tess.bounding_box_xmax, tess.bounding_box_ymax,
                tess.level_1_grid_desc, tess.level_2_grid_desc, tess.level_3_grid_desc, tess.level_4_grid_desc, tess.cells_per_object,
                ds.name, ds.type, i.fill_factor, i.is_padded, i.ignore_dup_key, i.allow_row_locks, i.allow_page_locks,
                i.optimize_for_sequential_key
            FROM sys.indexes AS i
            JOIN sys.index_columns AS ix ON ix.object_id = i.object_id AND ix.index_id = i.index_id
            JOIN sys.columns AS c ON c.object_id = ix.object_id AND c.column_id = ix.column_id
            LEFT JOIN sys.spatial_index_tessellations AS tess ON tess.object_id = i.object_id AND tess.index_id = i.index_id
            LEFT JOIN sys.data_spaces AS ds ON ds.data_space_id = i.data_space_id
            WHERE i.object_id = @object AND i.name IS NOT NULL AND i.is_primary_key = 0 AND
                i.is_unique_constraint = 0 AND i.is_hypothetical = 0
            ORDER BY i.index_id, ix.key_ordinal, ix.index_column_id;
            """, connection) { CommandTimeout = 10 };
        command.Parameters.Add("@object", System.Data.SqlDbType.Int).Value = table;
        var rows = await ReadCommandAsync(command, row =>
            new IndexColumn(row.GetInt32(0), row.GetString(1), row.GetByte(2), row.GetString(3), row.GetBoolean(4),
                OptionalString(row, 5), row.GetBoolean(6), row.GetBoolean(7), row.GetByte(8), row.GetBoolean(9),
                row.GetBoolean(10), row.GetString(11), SpatialOptions(row), OptionalString(row, 22), OptionalString(row, 23),
                row.GetByte(24), row.GetBoolean(25), row.GetBoolean(26), row.GetBoolean(27), row.GetBoolean(28), row.GetBoolean(29)),
            token).ConfigureAwait(false);
        var indexes = new List<DesignIndex>();
        var unsupported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in rows.GroupBy(row => row.Id))
        {
            var head = group.First();
            if (head.Type is not (1 or 2 or 4) || head.Disabled || head.HasFilter && head.Filter is null ||
                head.DataSpaceType?.TrimEnd() is not (null or "FG") || head.Type == 4 && head.Spatial.Length == 0)
            {
                indexes.Add(new DesignIndex(head.Name, head.TypeName.Replace('_', ' '), "(definition requires a hand-written migration)"));
                unsupported.Add(head.Name);
                continue;
            }

            var keys = group.Where(column => column.Ordinal > 0).OrderBy(column => column.Ordinal)
                .Select(column => QuoteIdentifier(column.Column) + (column.Descending ? " DESC" : ""));
            var includes = group.Where(column => column.Included).Select(column => QuoteIdentifier(column.Column)).ToArray();
            string kind = (head.Unique ? "UNIQUE " : "") + (head.Type == 1 ? "CLUSTERED" : "NONCLUSTERED");
            string definition = $"({string.Join(", ", keys)})" + (includes.Length == 0 ? "" : $" INCLUDE ({string.Join(", ", includes)})") +
                (head.Filter is { } filter ? " WHERE " + filter : "") + Options(head) +
                (head.DataSpace is { } space ? " ON " + QuoteIdentifier(space) : "");
            if (head.Type == 4)
            {
                kind = "SPATIAL";
                definition = $"({QuoteIdentifier(head.Column)})" + head.Spatial +
                    (head.DataSpace is { } filegroup ? " ON " + QuoteIdentifier(filegroup) : "");
            }
            indexes.Add(new DesignIndex(head.Name, kind, definition));
        }

        using var fullTextCommand = new SqlCommand("""
            SELECT cat.name, i.name, f.change_tracking_state_desc, f.is_enabled, c.name, fc.language_id,
                tc.name, fc.statistical_semantics, f.stoplist_id, sl.name, pl.name
            FROM sys.fulltext_indexes AS f
            JOIN sys.fulltext_catalogs AS cat ON cat.fulltext_catalog_id = f.fulltext_catalog_id
            JOIN sys.indexes AS i ON i.object_id = f.object_id AND i.index_id = f.unique_index_id
            JOIN sys.fulltext_index_columns AS fc ON fc.object_id = f.object_id
            JOIN sys.columns AS c ON c.object_id = fc.object_id AND c.column_id = fc.column_id
            LEFT JOIN sys.columns AS tc ON tc.object_id = fc.object_id AND tc.column_id = fc.type_column_id
            LEFT JOIN sys.fulltext_stoplists AS sl ON sl.stoplist_id = f.stoplist_id
            LEFT JOIN sys.registered_search_property_lists AS pl ON pl.property_list_id = f.property_list_id
            WHERE f.object_id = @object
            ORDER BY fc.column_id;
            """, connection) { CommandTimeout = 10 };
        fullTextCommand.Parameters.Add("@object", System.Data.SqlDbType.Int).Value = table;
        var fullText = await ReadCommandAsync(fullTextCommand, row =>
            (Catalog: row.GetString(0), Key: row.GetString(1), ChangeTracking: row.GetString(2), Enabled: row.GetBoolean(3),
                Column: QuoteIdentifier(row.GetString(4)) + (OptionalString(row, 6) is { } type ? " TYPE COLUMN " + QuoteIdentifier(type) : "") +
                    $" LANGUAGE {row.GetInt32(5)}" + (!row.IsDBNull(7) && row.GetBoolean(7) ? " STATISTICAL_SEMANTICS" : ""),
                StoplistId: row.IsDBNull(8) ? (int?)null : row.GetInt32(8), Stoplist: OptionalString(row, 9), Properties: OptionalString(row, 10)),
            token).ConfigureAwait(false);
        if (fullText.Count > 0)
        {
            var first = fullText[0];
            string name = "FULLTEXT";
            while (indexes.Any(index => index.Name == name))
            {
                name += "_";
            }
            string stoplist = first.StoplistId switch { null => "OFF", 0 => "SYSTEM", _ => QuoteIdentifier(first.Stoplist ?? "") };
            string properties = first.Properties is { } list ? ", SEARCH PROPERTY LIST = " + QuoteIdentifier(list) : "";
            indexes.Add(new DesignIndex(name, "FULLTEXT", $"({string.Join(", ", fullText.Select(item => item.Column))}) " +
                $"KEY INDEX {QuoteIdentifier(first.Key)} ON {QuoteIdentifier(first.Catalog)} " +
                $"WITH (CHANGE_TRACKING = {first.ChangeTracking}, STOPLIST = {stoplist}{properties})"));
            if (!first.Enabled || first.StoplistId is > 0 && first.Stoplist is null)
            {
                unsupported.Add(name);
            }
        }
        return (indexes, unsupported);
    }

    private static string Options(IndexColumn index)
    {
        var options = new List<string>();
        if (index.Fill > 0) options.Add($"FILLFACTOR = {index.Fill}");
        if (index.Pad) options.Add("PAD_INDEX = ON");
        if (index.IgnoreDuplicate) options.Add("IGNORE_DUP_KEY = ON");
        if (!index.RowLocks) options.Add("ALLOW_ROW_LOCKS = OFF");
        if (!index.PageLocks) options.Add("ALLOW_PAGE_LOCKS = OFF");
        if (index.Sequential) options.Add("OPTIMIZE_FOR_SEQUENTIAL_KEY = ON");
        return options.Count == 0 ? "" : $" WITH ({string.Join(", ", options)})";
    }

    private static string SpatialOptions(SqlDataReader row)
    {
        if (OptionalString(row, 12) is not { } scheme)
        {
            return "";
        }
        var options = new List<string>();
        if (!row.IsDBNull(13))
        {
            string range = string.Join(", ", Enumerable.Range(13, 4)
                .Select(index => row.GetDouble(index).ToString("R", CultureInfo.InvariantCulture)));
            options.Add($"BOUNDING_BOX = ({range})");
        }
        if (!row.IsDBNull(17))
        {
            options.Add($"GRIDS = ({string.Join(", ", Enumerable.Range(17, 4).Select(row.GetString))})");
        }
        if (!row.IsDBNull(21))
        {
            options.Add($"CELLS_PER_OBJECT = {row.GetInt32(21)}");
        }
        return $" USING {scheme}" + (options.Count == 0 ? "" : $" WITH ({string.Join(", ", options)})");
    }

    private sealed record IndexColumn(int Id, string Name, byte Type, string TypeName, bool Unique, string? Filter,
        bool HasFilter, bool Disabled, byte Ordinal, bool Descending, bool Included, string Column, string Spatial,
        string? DataSpace, string? DataSpaceType, byte Fill, bool Pad, bool IgnoreDuplicate, bool RowLocks, bool PageLocks, bool Sequential);
}
