using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog
{
    public Task<IReadOnlyList<CatalogMemberPath>> ListMemberPathsAsync(string schema, CancellationToken token) =>
        ReadMetadataAsync($"""
            WITH member_names AS (
                SELECT TABLE_NAME, COLUMN_NAME AS member_name, {(int)CatalogPart.Columns} AS part FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = ?schema AND CAST(TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
                UNION ALL
                SELECT TABLE_NAME, CONSTRAINT_NAME,
                    CASE WHEN CONSTRAINT_TYPE IN ('PRIMARY KEY', 'FOREIGN KEY', 'UNIQUE') THEN {(int)CatalogPart.Keys}
                         ELSE {(int)CatalogPart.Constraints} END
                FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS
                WHERE TABLE_SCHEMA = ?schema AND CAST(TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
                UNION ALL
                SELECT EVENT_OBJECT_TABLE, TRIGGER_NAME, {(int)CatalogPart.Triggers} FROM INFORMATION_SCHEMA.TRIGGERS
                WHERE EVENT_OBJECT_SCHEMA = ?schema AND CAST(EVENT_OBJECT_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
                UNION ALL
                SELECT TABLE_NAME, INDEX_NAME, {(int)CatalogPart.Indexes} FROM INFORMATION_SCHEMA.STATISTICS
                WHERE TABLE_SCHEMA = ?schema AND CAST(TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
            )
            SELECT t.TABLE_NAME, t.TABLE_TYPE, m.part, m.member_name
            FROM member_names AS m
            JOIN INFORMATION_SCHEMA.TABLES AS t ON CAST(t.TABLE_NAME AS BINARY) = CAST(m.TABLE_NAME AS BINARY)
            WHERE t.TABLE_SCHEMA = ?schema AND CAST(t.TABLE_SCHEMA AS BINARY) = CAST(?schema AS BINARY)
            ORDER BY t.TABLE_NAME, m.part, m.member_name
            """, command => command.Parameters.AddWithValue("schema", schema),
            row => new CatalogMemberPath(new DatabaseObject(schema, row.GetString(0),
                row.GetString(1) is "VIEW" or "SYSTEM VIEW" ? DatabaseObjectKind.View : DatabaseObjectKind.Table),
                (CatalogPart)row.GetInt32(2), row.GetString(3)), token);
}
