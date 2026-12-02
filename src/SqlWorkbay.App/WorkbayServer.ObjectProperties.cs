using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.App;

internal enum TableMaintenanceAction
{
    AnalyzeTable,
    OptimizeTable,
    UpdateStatistics,
    ReorganizeIndex,
    RebuildIndex
}

internal sealed partial class WorkbayServer
{
    internal Task<DatabaseProperties> ReadDatabasePropertiesAsync(string database, CancellationToken token) =>
        MySql?.ReadDatabasePropertiesAsync(database, token) ?? SqlServer!.ReadDatabasePropertiesAsync(database, token);

    internal Task<ObjectProperties> ReadObjectPropertiesAsync(DatabaseObject item, CancellationToken token) =>
        MySql?.ReadObjectPropertiesAsync(item, token) ?? SqlServer!.ReadObjectPropertiesAsync(item, token);

    internal Task<decimal> CountTableRowsAsync(DatabaseObject table, CancellationToken token) =>
        MySql?.CountTableRowsAsync(table, token) ?? SqlServer!.CountTableRowsAsync(table, token);

    internal static string TableMaintenanceSql(DatabaseObject table, TableMaintenanceAction action, ObjectIndex? index) => action switch
    {
        TableMaintenanceAction.AnalyzeTable => MySqlCatalog.AnalyzeTableSql(table),
        TableMaintenanceAction.OptimizeTable => MySqlCatalog.OptimizeTableSql(table),
        TableMaintenanceAction.UpdateStatistics => SqlServerCatalog.UpdateStatisticsSql(table),
        TableMaintenanceAction.ReorganizeIndex or TableMaintenanceAction.RebuildIndex when index is not null =>
            SqlServerCatalog.IndexMaintenanceSql(table, index, rebuild: action == TableMaintenanceAction.RebuildIndex),
        _ => throw new ArgumentException("Choose a maintenance action and its target.", nameof(action))
    };

    internal Task<TableMaintenanceResult> RunTableMaintenanceAsync(
        DatabaseObject table, TableMaintenanceAction action, ObjectIndex? index, CancellationToken token) => action switch
    {
        TableMaintenanceAction.AnalyzeTable => MySql!.AnalyzeTableAsync(table, token),
        TableMaintenanceAction.OptimizeTable => MySql!.OptimizeTableAsync(table, token),
        TableMaintenanceAction.UpdateStatistics => SqlServer!.UpdateStatisticsAsync(table, token),
        TableMaintenanceAction.ReorganizeIndex or TableMaintenanceAction.RebuildIndex when index is not null =>
            SqlServer!.MaintainIndexAsync(table, index, rebuild: action == TableMaintenanceAction.RebuildIndex, token),
        _ => throw new ArgumentException("Choose a maintenance action and its target.", nameof(action))
    };
}
