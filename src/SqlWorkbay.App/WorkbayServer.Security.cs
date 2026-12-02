using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed partial class WorkbayServer
{
    internal Task<SecurityPrincipals> ListSecurityPrincipalsAsync(string? Database, CancellationToken Token) =>
        MySql?.ListSecurityPrincipalsAsync(Token) ?? SqlServer!.ListSecurityPrincipalsAsync(Database, Token);

    internal Task<SecurityDetails> ReadSecurityDetailsAsync(string? Database, SecurityPrincipal Principal, CancellationToken Token) =>
        MySql?.ReadSecurityDetailsAsync(Principal, Token) ?? SqlServer!.ReadSecurityDetailsAsync(Database, Principal, Token);

    internal Task<IReadOnlyList<string>> ListPermissionChoicesAsync(string? Database, SecurityPermissionScope Scope, CancellationToken Token) =>
        MySql?.ListPermissionChoicesAsync(Scope, Token) ?? SqlServer!.ListPermissionChoicesAsync(Database, Scope, Token);

    internal Task<SecurityStatement> BuildSecurityStatementAsync(string? Database, SecurityChange Change, CancellationToken Token) =>
        MySql?.BuildSecurityStatementAsync(Change, Token) ?? SqlServer!.BuildSecurityStatementAsync(Database, Change, Token);

    internal Task ExecuteSecurityStatementAsync(string? Database, SecurityStatement Statement, string? Password, CancellationToken Token) =>
        MySql?.ExecuteSecurityStatementAsync(Statement, Password, Token) ??
        SqlServer!.ExecuteSecurityStatementAsync(Database, Statement, Password, Token);

    internal Task<IReadOnlyList<DatabaseObject>> ListSecurityObjectsAsync(string Database, SecurityPermissionScope Scope, CancellationToken Token)
    {
        if (MySql is { } Mysql)
        {
            return Scope switch
            {
                SecurityPermissionScope.Procedure => Mysql.ListRoutinesAsync(Database, DatabaseObjectKind.Procedure, Token),
                SecurityPermissionScope.Function => Mysql.ListRoutinesAsync(Database, DatabaseObjectKind.Function, Token),
                _ => Mysql.ListObjectsAsync(Database, Token)
            };
        }
        return SqlServer!.ListSecurityObjectsAsync(Database, Token);
    }

    internal async Task<IReadOnlyList<string>> ListSecurityColumnsAsync(DatabaseObject Table, CancellationToken Token)
    {
        if (MySql is { } Mysql)
        {
            return (await Mysql.ListColumnsAsync(Table.Schema, Table.Name, Token).ConfigureAwait(false)).Select(Column => Column.Name).ToArray();
        }
        return (await SqlServer!.ListColumnsAsync(Table, Token).ConfigureAwait(false)).Select(Column => Column.Name).ToArray();
    }
}
