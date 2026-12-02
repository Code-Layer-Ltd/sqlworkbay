using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    public static string UpdateStatisticsSql(DatabaseObject table)
    {
        if (table.Kind != DatabaseObjectKind.Table)
        {
            throw new ArgumentException("Choose a table to update its statistics.", nameof(table));
        }
        return $"UPDATE STATISTICS {SqlServerLanguage.QualifiedName(table with { Database = null })};";
    }

    public static bool CanMaintainIndex(ObjectIndex index, bool rebuild) =>
        !index.IsDisabled && index.AllowsPageLocks is { } allowPageLocks && index.Type switch
        {
            "CLUSTERED" or "NONCLUSTERED" => rebuild || allowPageLocks,
            "CLUSTERED COLUMNSTORE" or "NONCLUSTERED COLUMNSTORE" => true,
            "XML" or "SPATIAL" => rebuild,
            _ => false
        };

    public static string IndexMaintenanceSql(DatabaseObject table, ObjectIndex index, bool rebuild)
    {
        if (table.Kind != DatabaseObjectKind.Table)
        {
            throw new ArgumentException("Choose a table for index maintenance.", nameof(table));
        }
        if (!CanMaintainIndex(index, rebuild))
        {
            throw new ArgumentException("The selected index does not support this action.", nameof(index));
        }
        string action = rebuild ? "REBUILD" : "REORGANIZE";
        string name = SqlServerLanguage.QuoteIdentifier(index.Name);
        string target = SqlServerLanguage.QualifiedName(table with { Database = null });
        return $"ALTER INDEX {name} ON {target} {action};";
    }

    public Task<TableMaintenanceResult> UpdateStatisticsAsync(DatabaseObject table, CancellationToken token) =>
        RunTableMaintenanceAsync(table.DatabaseName, UpdateStatisticsSql(table), token);

    public Task<TableMaintenanceResult> MaintainIndexAsync(DatabaseObject table, ObjectIndex index, bool rebuild, CancellationToken token) =>
        RunTableMaintenanceAsync(table.DatabaseName, IndexMaintenanceSql(table, index, rebuild), token);

    private async Task<TableMaintenanceResult> RunTableMaintenanceAsync(string database, string sql, CancellationToken token)
    {
        await using var connection = SqlServerSession.CreateConnection(options, database);
        await connection.OpenAsync(token).ConfigureAwait(false);
        var messages = new ConcurrentQueue<string>();
        connection.InfoMessage += (_, e) => messages.Enqueue(e.Message);
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        return new TableMaintenanceResult(true, messages.ToArray());
    }
}
