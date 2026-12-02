using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;
using static SqlWorkbay.SqlServer.SqlServerLanguage;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    public async Task<ITableDesign> ReadNewTableDesignAsync(string Database, string? Schema, CancellationToken Token)
    {
        await using var Connection = SqlServerSession.CreateConnection(OptionsArgument, Database);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        await using var Command = new SqlCommand("SELECT SCHEMA_NAME();", Connection) { CommandTimeout = 10 };
        Schema ??= await Command.ExecuteScalarAsync(Token).ConfigureAwait(false) as string ?? "dbo";
        var Design = new SqlServerTableDesign(new DatabaseObject(Schema, "", DatabaseObjectKind.Table, Database), [], [], false);
        if (Connection.ServerVersion.StartsWith("17.", StringComparison.Ordinal))
        {
            Design.Enable2025Types();
        }
        return Design;
    }

    public async Task<ITableDesign> ReadTableDesignAsync(DatabaseObject Table, CancellationToken Token)
    {
        await using var Connection = SqlServerSession.CreateConnection(OptionsArgument, Table.DatabaseName);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        await using var ColumnsCommand = new SqlCommand(ColumnsSql + " AND o.type = 'U' ORDER BY c.column_id;", Connection) { CommandTimeout = 10 };
        AddObjectParameters(ColumnsCommand, Table);
        var Columns = await ReadCommandAsync(ColumnsCommand, ReadColumn, Token).ConfigureAwait(false);
        if (Columns.Count == 0)
        {
            throw new InvalidOperationException("The table definition is unavailable to this account.");
        }

        await using var ReadOnlyCommand = new SqlCommand("""
            SELECT CONVERT(bit, CASE WHEN is_memory_optimized = 1 OR is_filetable = 1 OR temporal_type <> 0 OR
                ledger_type <> 0 OR is_node = 1 OR is_edge = 1 THEN 1 ELSE 0 END)
            FROM sys.tables WHERE object_id = @object;
            """, Connection) { CommandTimeout = 10 };
        int Id = Columns[0].ObjectId;
        ReadOnlyCommand.Parameters.Add("@object", System.Data.SqlDbType.Int).Value = Id;
        bool ReadOnlyTable = await ReadOnlyCommand.ExecuteScalarAsync(Token).ConfigureAwait(false) is true;
        var (Indexes, Unsupported) = await ReadIndexesAsync(Connection, Id, Token).ConfigureAwait(false);
        var Design = new SqlServerTableDesign(Table, Columns, Indexes, ReadOnlyTable, Unsupported);
        if (Connection.ServerVersion.StartsWith("17.", StringComparison.Ordinal))
        {
            Design.Enable2025Types();
        }
        return Design;
    }

    private static async Task<(IReadOnlyList<DesignIndex>, HashSet<string>)> ReadIndexesAsync(SqlConnection Connection, int Table, CancellationToken Token)
    {
        await using var Command = new SqlCommand("""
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
            """, Connection) { CommandTimeout = 10 };
        Command.Parameters.Add("@object", System.Data.SqlDbType.Int).Value = Table;
        var Rows = await ReadCommandAsync(Command, Row =>
            new IndexColumn(Row.GetInt32(0), Row.GetString(1), Row.GetByte(2), Row.GetString(3), Row.GetBoolean(4),
                OptionalString(Row, 5), Row.GetBoolean(6), Row.GetBoolean(7), Row.GetByte(8), Row.GetBoolean(9),
                Row.GetBoolean(10), Row.GetString(11), SpatialOptions(Row), OptionalString(Row, 22), OptionalString(Row, 23),
                Row.GetByte(24), Row.GetBoolean(25), Row.GetBoolean(26), Row.GetBoolean(27), Row.GetBoolean(28), Row.GetBoolean(29)),
            Token).ConfigureAwait(false);
        var Indexes = new List<DesignIndex>();
        var Unsupported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var Group in Rows.GroupBy(Row => Row.Id))
        {
            var Head = Group.First();
            if (Head.Type is not (1 or 2 or 4) || Head.Disabled || (Head.HasFilter && Head.Filter is null) ||
                Head.DataSpaceType?.TrimEnd() is not (null or "FG") || (Head.Type == 4 && Head.Spatial.Length == 0))
            {
                Indexes.Add(new DesignIndex(Head.Name, Head.TypeName.Replace('_', ' '), "(definition requires a hand-written migration)"));
                Unsupported.Add(Head.Name);
                continue;
            }

            var Keys = Group.Where(Column => Column.Ordinal > 0).OrderBy(Column => Column.Ordinal)
                .Select(Column => QuoteIdentifier(Column.Column) + (Column.Descending ? " DESC" : ""));
            var Includes = Group.Where(Column => Column.Included).Select(Column => QuoteIdentifier(Column.Column)).ToArray();
            string Kind = (Head.Unique ? "UNIQUE " : "") + (Head.Type == 1 ? "CLUSTERED" : "NONCLUSTERED");
            string Definition = $"({string.Join(", ", Keys)})" + (Includes.Length == 0 ? "" : $" INCLUDE ({string.Join(", ", Includes)})") +
                (Head.Filter is { } Filter ? " WHERE " + Filter : "") + Options(Head) +
                (Head.DataSpace is { } Space ? " ON " + QuoteIdentifier(Space) : "");
            if (Head.Type == 4)
            {
                Kind = "SPATIAL";
                Definition = $"({QuoteIdentifier(Head.Column)})" + Head.Spatial +
                    (Head.DataSpace is { } Filegroup ? " ON " + QuoteIdentifier(Filegroup) : "");
            }
            Indexes.Add(new DesignIndex(Head.Name, Kind, Definition));
        }

        await using var FullTextCommand = new SqlCommand("""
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
            """, Connection) { CommandTimeout = 10 };
        FullTextCommand.Parameters.Add("@object", System.Data.SqlDbType.Int).Value = Table;
        var FullText = await ReadCommandAsync(FullTextCommand, Row =>
            (Catalog: Row.GetString(0), Key: Row.GetString(1), ChangeTracking: Row.GetString(2), Enabled: Row.GetBoolean(3),
                Column: QuoteIdentifier(Row.GetString(4)) + (OptionalString(Row, 6) is { } Type ? " TYPE COLUMN " + QuoteIdentifier(Type) : "") +
                    $" LANGUAGE {Row.GetInt32(5)}" + (!Row.IsDBNull(7) && Row.GetBoolean(7) ? " STATISTICAL_SEMANTICS" : ""),
                StoplistId: Row.IsDBNull(8) ? (int?)null : Row.GetInt32(8), Stoplist: OptionalString(Row, 9), Properties: OptionalString(Row, 10)),
            Token).ConfigureAwait(false);
        if (FullText.Count > 0)
        {
            var First = FullText[0];
            string Name = "FULLTEXT";
            while (Indexes.Any(Index => Index.Name == Name))
            {
                Name += "_";
            }
            string Stoplist = First.StoplistId switch { null => "OFF", 0 => "SYSTEM", _ => QuoteIdentifier(First.Stoplist ?? "") };
            string Properties = First.Properties is { } ListValue ? ", SEARCH PROPERTY LIST = " + QuoteIdentifier(ListValue) : "";
            Indexes.Add(new DesignIndex(Name, "FULLTEXT", $"({string.Join(", ", FullText.Select(Item => Item.Column))}) " +
                $"KEY INDEX {QuoteIdentifier(First.Key)} ON {QuoteIdentifier(First.Catalog)} " +
                $"WITH (CHANGE_TRACKING = {First.ChangeTracking}, STOPLIST = {Stoplist}{Properties})"));
            if (!First.Enabled || (First.StoplistId is > 0 && First.Stoplist is null))
            {
                Unsupported.Add(Name);
            }
        }
        return (Indexes, Unsupported);
    }

    private static string Options(IndexColumn Index) =>
        IndexOptions(Index.Fill, Index.Pad, Index.IgnoreDuplicate, Index.RowLocks, Index.PageLocks, Index.Sequential);

    private static string IndexOptions(byte Fill, bool Pad, bool IgnoreDuplicate, bool RowLocks, bool PageLocks, bool Sequential)
    {
        var Options = new List<string>();
        if (Fill > 0) Options.Add($"FILLFACTOR = {Fill}");
        if (Pad) Options.Add("PAD_INDEX = ON");
        if (IgnoreDuplicate) Options.Add("IGNORE_DUP_KEY = ON");
        if (!RowLocks) Options.Add("ALLOW_ROW_LOCKS = OFF");
        if (!PageLocks) Options.Add("ALLOW_PAGE_LOCKS = OFF");
        if (Sequential) Options.Add("OPTIMIZE_FOR_SEQUENTIAL_KEY = ON");
        return Options.Count == 0 ? "" : $" WITH ({string.Join(", ", Options)})";
    }

    private static string SpatialOptions(SqlDataReader Row)
    {
        if (OptionalString(Row, 12) is not { } Scheme)
        {
            return "";
        }
        var Options = new List<string>();
        if (!Row.IsDBNull(13))
        {
            string Range = string.Join(", ", Enumerable.Range(13, 4)
                .Select(Index => Row.GetDouble(Index).ToString("R", CultureInfo.InvariantCulture)));
            Options.Add($"BOUNDING_BOX = ({Range})");
        }
        if (!Row.IsDBNull(17))
        {
            Options.Add($"GRIDS = ({string.Join(", ", Enumerable.Range(17, 4).Select(Row.GetString))})");
        }
        if (!Row.IsDBNull(21))
        {
            Options.Add($"CELLS_PER_OBJECT = {Row.GetInt32(21)}");
        }
        return $" USING {Scheme}" + (Options.Count == 0 ? "" : $" WITH ({string.Join(", ", Options)})");
    }

    private sealed record IndexColumn(int Id, string Name, byte Type, string TypeName, bool Unique, string? Filter,
        bool HasFilter, bool Disabled, byte Ordinal, bool Descending, bool Included, string Column, string Spatial,
        string? DataSpace, string? DataSpaceType, byte Fill, bool Pad, bool IgnoreDuplicate, bool RowLocks, bool PageLocks, bool Sequential);
}
