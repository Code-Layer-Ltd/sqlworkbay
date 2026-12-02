using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    public Task<IReadOnlyList<CatalogMemberPath>> ListMemberPathsAsync(string Database, CancellationToken Token) =>
        ReadAsync(Database, $"""
            WITH member_names AS (
                SELECT object_id, name, {(int)CatalogPart.Columns} AS part FROM sys.columns
                UNION ALL
                SELECT parent_object_id, name,
                    CASE WHEN type IN ('PK', 'F', 'UQ') THEN {(int)CatalogPart.Keys}
                         WHEN type IN ('TR', 'TA') THEN {(int)CatalogPart.Triggers}
                         ELSE {(int)CatalogPart.Constraints} END
                FROM sys.objects WHERE type IN ('PK', 'F', 'UQ', 'TR', 'TA', 'C', 'D')
                UNION ALL
                SELECT object_id, name, {(int)CatalogPart.Indexes} FROM sys.indexes
                WHERE name IS NOT NULL AND is_hypothetical = 0
                UNION ALL
                SELECT f.object_id, cat.name, {(int)CatalogPart.Indexes} FROM sys.fulltext_indexes AS f
                JOIN sys.fulltext_catalogs AS cat ON cat.fulltext_catalog_id = f.fulltext_catalog_id
            )
            SELECT s.name, o.name, o.type, m.part, m.name
            FROM member_names AS m
            JOIN sys.objects AS o ON o.object_id = m.object_id
            JOIN sys.schemas AS s ON s.schema_id = o.schema_id
            WHERE o.is_ms_shipped = 0 AND (o.type = 'U' OR (o.type = 'V' AND m.part = {(int)CatalogPart.Columns}))
            ORDER BY s.name, o.name, m.part, m.name;
            """, null, Row => new CatalogMemberPath(
                new DatabaseObject(Row.GetString(0), Row.GetString(1),
                    Row.GetString(2).TrimEnd() == "V" ? DatabaseObjectKind.View : DatabaseObjectKind.Table, Database),
                (CatalogPart)Row.GetInt32(3), Row.GetString(4)), Token);
}
