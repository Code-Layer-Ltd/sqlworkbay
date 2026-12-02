using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog
{
    public static string AnalyzeTableSql(DatabaseObject table) => TableMaintenanceSql("ANALYZE TABLE", table);

    public static string OptimizeTableSql(DatabaseObject table) => TableMaintenanceSql("OPTIMIZE TABLE", table);

    public Task<TableMaintenanceResult> AnalyzeTableAsync(DatabaseObject table, CancellationToken token) =>
        RunTableMaintenanceAsync(AnalyzeTableSql(table), token);

    public Task<TableMaintenanceResult> OptimizeTableAsync(DatabaseObject table, CancellationToken token) =>
        RunTableMaintenanceAsync(OptimizeTableSql(table), token);

    private static string TableMaintenanceSql(string command, DatabaseObject table)
    {
        if (table.Kind != DatabaseObjectKind.Table)
        {
            throw new ArgumentException("Choose a table for maintenance.", nameof(table));
        }
        return $"{command} {MySqlStatements.QualifiedName(table.Schema, table.Name)};";
    }

    private async Task<TableMaintenanceResult> RunTableMaintenanceAsync(string sql, CancellationToken token)
    {
        await using var connection = MySqlSession.CreateConnection(options, database: null);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = new MySqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);

        var messages = new List<string>();
        bool completed = false;
        bool failed = false;
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            string type = reader.GetString(2);
            string message = reader.GetString(3);
            messages.Add($"{type}: {message}");
            failed |= type.Equals("error", StringComparison.OrdinalIgnoreCase);
            completed |= type.Equals("status", StringComparison.OrdinalIgnoreCase) &&
                (message.Equals("OK", StringComparison.OrdinalIgnoreCase) ||
                 message.Equals("Table is already up to date", StringComparison.OrdinalIgnoreCase));
        }
        return new TableMaintenanceResult(completed && !failed, messages);
    }
}
