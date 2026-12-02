using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    public static string UpdateStatisticsSql(DatabaseObject Table)
    {
        if (Table.Kind != DatabaseObjectKind.Table)
        {
            throw new ArgumentException("Choose a table to update its statistics.", nameof(Table));
        }
        return $"UPDATE STATISTICS {SqlServerLanguage.QualifiedName(Table with { Database = null })};";
    }

    public static bool CanMaintainIndex(ObjectIndex Index, bool Rebuild) =>
        !Index.IsDisabled && Index.AllowsPageLocks is { } AllowPageLocks && Index.Type switch
        {
            "CLUSTERED" or "NONCLUSTERED" => Rebuild || AllowPageLocks,
            "CLUSTERED COLUMNSTORE" or "NONCLUSTERED COLUMNSTORE" => true,
            "XML" or "SPATIAL" => Rebuild,
            _ => false
        };

    public static string IndexMaintenanceSql(DatabaseObject Table, ObjectIndex Index, bool Rebuild)
    {
        if (Table.Kind != DatabaseObjectKind.Table)
        {
            throw new ArgumentException("Choose a table for index maintenance.", nameof(Table));
        }
        if (!CanMaintainIndex(Index, Rebuild))
        {
            throw new ArgumentException("The selected index does not support this action.", nameof(Index));
        }
        string Action = Rebuild ? "REBUILD" : "REORGANIZE";
        string Name = SqlServerLanguage.QuoteIdentifier(Index.Name);
        string Target = SqlServerLanguage.QualifiedName(Table with { Database = null });
        return $"ALTER INDEX {Name} ON {Target} {Action};";
    }

    public Task<TableMaintenanceResult> UpdateStatisticsAsync(DatabaseObject Table, CancellationToken Token) =>
        RunTableMaintenanceAsync(Table.DatabaseName, UpdateStatisticsSql(Table), Token);

    public Task<TableMaintenanceResult> MaintainIndexAsync(DatabaseObject Table, ObjectIndex Index, bool Rebuild, CancellationToken Token) =>
        RunTableMaintenanceAsync(Table.DatabaseName, IndexMaintenanceSql(Table, Index, Rebuild), Token);

    private async Task<TableMaintenanceResult> RunTableMaintenanceAsync(string Database, string Sql, CancellationToken Token)
    {
        await using var Connection = SqlServerSession.CreateConnection(OptionsArgument, Database);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        var Messages = new ConcurrentQueue<string>();
        Connection.InfoMessage += (_, E) => Messages.Enqueue(E.Message);
        await using var Command = new SqlCommand(Sql, Connection) { CommandTimeout = 0 };
        await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
        return new TableMaintenanceResult(true, Messages.ToArray());
    }
}
