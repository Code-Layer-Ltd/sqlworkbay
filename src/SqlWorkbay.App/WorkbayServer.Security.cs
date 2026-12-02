using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed partial class WorkbayServer
{
    internal Task<SecurityPrincipals> ListSecurityPrincipalsAsync(string? database, CancellationToken token) =>
        MySql?.ListSecurityPrincipalsAsync(token) ?? SqlServer!.ListSecurityPrincipalsAsync(database, token);

    internal Task<SecurityDetails> ReadSecurityDetailsAsync(string? database, SecurityPrincipal principal, CancellationToken token) =>
        MySql?.ReadSecurityDetailsAsync(principal, token) ?? SqlServer!.ReadSecurityDetailsAsync(database, principal, token);

    internal Task<IReadOnlyList<string>> ListPermissionChoicesAsync(string? database, SecurityPermissionScope scope, CancellationToken token) =>
        MySql?.ListPermissionChoicesAsync(scope, token) ?? SqlServer!.ListPermissionChoicesAsync(database, scope, token);

    internal Task<SecurityStatement> BuildSecurityStatementAsync(string? database, SecurityChange change, CancellationToken token) =>
        MySql?.BuildSecurityStatementAsync(change, token) ?? SqlServer!.BuildSecurityStatementAsync(database, change, token);

    internal Task ExecuteSecurityStatementAsync(string? database, SecurityStatement statement, string? password, CancellationToken token) =>
        MySql?.ExecuteSecurityStatementAsync(statement, password, token) ??
        SqlServer!.ExecuteSecurityStatementAsync(database, statement, password, token);

    internal Task<IReadOnlyList<DatabaseObject>> ListSecurityObjectsAsync(string database, SecurityPermissionScope scope, CancellationToken token)
    {
        if (MySql is { } mysql)
        {
            return scope switch
            {
                SecurityPermissionScope.Procedure => mysql.ListRoutinesAsync(database, DatabaseObjectKind.Procedure, token),
                SecurityPermissionScope.Function => mysql.ListRoutinesAsync(database, DatabaseObjectKind.Function, token),
                _ => mysql.ListObjectsAsync(database, token)
            };
        }
        return SqlServer!.ListSecurityObjectsAsync(database, token);
    }

    internal async Task<IReadOnlyList<string>> ListSecurityColumnsAsync(DatabaseObject table, CancellationToken token)
    {
        if (MySql is { } mysql)
        {
            return (await mysql.ListColumnsAsync(table.Schema, table.Name, token).ConfigureAwait(false)).Select(column => column.Name).ToArray();
        }
        return (await SqlServer!.ListColumnsAsync(table, token).ConfigureAwait(false)).Select(column => column.Name).ToArray();
    }
}
