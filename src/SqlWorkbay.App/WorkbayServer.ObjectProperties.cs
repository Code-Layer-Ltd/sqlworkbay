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
    internal Task<DatabaseProperties> ReadDatabasePropertiesAsync(string Database, CancellationToken Token) =>
        MySql?.ReadDatabasePropertiesAsync(Database, Token) ?? SqlServer!.ReadDatabasePropertiesAsync(Database, Token);

    internal Task<ObjectProperties> ReadObjectPropertiesAsync(DatabaseObject Item, CancellationToken Token) =>
        MySql?.ReadObjectPropertiesAsync(Item, Token) ?? SqlServer!.ReadObjectPropertiesAsync(Item, Token);

    internal Task<decimal> CountTableRowsAsync(DatabaseObject Table, CancellationToken Token) =>
        MySql?.CountTableRowsAsync(Table, Token) ?? SqlServer!.CountTableRowsAsync(Table, Token);

    internal static string TableMaintenanceSql(DatabaseObject Table, TableMaintenanceAction Action, ObjectIndex? Index) => Action switch
    {
        TableMaintenanceAction.AnalyzeTable => MySqlCatalog.AnalyzeTableSql(Table),
        TableMaintenanceAction.OptimizeTable => MySqlCatalog.OptimizeTableSql(Table),
        TableMaintenanceAction.UpdateStatistics => SqlServerCatalog.UpdateStatisticsSql(Table),
        TableMaintenanceAction.ReorganizeIndex or TableMaintenanceAction.RebuildIndex when Index is not null =>
            SqlServerCatalog.IndexMaintenanceSql(Table, Index, Rebuild: Action == TableMaintenanceAction.RebuildIndex),
        _ => throw new ArgumentException("Choose a maintenance action and its target.", nameof(Action))
    };

    internal Task<TableMaintenanceResult> RunTableMaintenanceAsync(
        DatabaseObject Table, TableMaintenanceAction Action, ObjectIndex? Index, CancellationToken Token) => Action switch
        {
            TableMaintenanceAction.AnalyzeTable => MySql!.AnalyzeTableAsync(Table, Token),
            TableMaintenanceAction.OptimizeTable => MySql!.OptimizeTableAsync(Table, Token),
            TableMaintenanceAction.UpdateStatistics => SqlServer!.UpdateStatisticsAsync(Table, Token),
            TableMaintenanceAction.ReorganizeIndex or TableMaintenanceAction.RebuildIndex when Index is not null =>
                SqlServer!.MaintainIndexAsync(Table, Index, Rebuild: Action == TableMaintenanceAction.RebuildIndex, Token),
            _ => throw new ArgumentException("Choose a maintenance action and its target.", nameof(Action))
        };
}
