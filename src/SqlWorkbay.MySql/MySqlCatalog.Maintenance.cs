using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog
{
    public static string AnalyzeTableSql(DatabaseObject Table) => TableMaintenanceSql("ANALYZE TABLE", Table);

    public static string OptimizeTableSql(DatabaseObject Table) => TableMaintenanceSql("OPTIMIZE TABLE", Table);

    public Task<TableMaintenanceResult> AnalyzeTableAsync(DatabaseObject Table, CancellationToken Token) =>
        RunTableMaintenanceAsync(AnalyzeTableSql(Table), Token);

    public Task<TableMaintenanceResult> OptimizeTableAsync(DatabaseObject Table, CancellationToken Token) =>
        RunTableMaintenanceAsync(OptimizeTableSql(Table), Token);

    private static string TableMaintenanceSql(string Command, DatabaseObject Table)
    {
        if (Table.Kind != DatabaseObjectKind.Table)
        {
            throw new ArgumentException("Choose a table for maintenance.", nameof(Table));
        }
        return $"{Command} {MySqlStatements.QualifiedName(Table.Schema, Table.Name)};";
    }

    private async Task<TableMaintenanceResult> RunTableMaintenanceAsync(string Sql, CancellationToken Token)
    {
        await using var Connection = MySqlSession.CreateConnection(Options, TargetDatabase: null);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        await using var Command = new MySqlCommand(Sql, Connection) { CommandTimeout = 0 };
        await using var Reader = await Command.ExecuteReaderAsync(Token).ConfigureAwait(false);

        var Messages = new List<string>();
        bool Completed = false;
        bool Failed = false;
        while (await Reader.ReadAsync(Token).ConfigureAwait(false))
        {
            string Type = Reader.GetString(2);
            string Message = Reader.GetString(3);
            Messages.Add($"{Type}: {Message}");
            Failed |= Type.Equals("error", StringComparison.OrdinalIgnoreCase);
            Completed |= Type.Equals("status", StringComparison.OrdinalIgnoreCase) &&
                (Message.Equals("OK", StringComparison.OrdinalIgnoreCase) ||
                 Message.Equals("Table is already up to date", StringComparison.OrdinalIgnoreCase));
        }
        return new TableMaintenanceResult(Completed && !Failed, Messages);
    }
}
