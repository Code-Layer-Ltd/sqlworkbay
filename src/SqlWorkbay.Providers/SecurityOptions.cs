using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal sealed record SecurityOptions(
    string PrincipalLabel, bool UsesAccountHost, bool ChoosePermissionDatabase, bool SupportsRoleAdminOption,
    string DisableLabel, string EnableLabel, string DisableButton, string EnableButton, int? PasswordMaxLength,
    Func<string?, SecurityAction[]> CreateActions, SecurityAction[] RoleActions, SecurityAction[] PermissionActions,
    Func<string?, SecurityPermissionScope[]> PermissionScopes, Func<SecurityPermissionScope, string> ScopeLabel,
    Func<SecurityAction, string?, SecurityPrincipalKind> PrincipalKind, Func<SecurityPrincipal, bool> IsRoleChoice,
    Func<SecurityPrincipal, bool> CanManage, Func<SecurityPrincipal, bool> CanChangeStatus,
    Func<SecurityPrincipal, bool> CanChangePassword)
{
    internal static SecurityOptions Accounts { get; } = new("accounts", true, true, true, "Lock account", "Unlock account", "_Lock…", "_Unlock…", null,
        _ => [SecurityAction.CreateAccount, SecurityAction.CreateRole],
        [SecurityAction.AddRole, SecurityAction.RemoveRole, SecurityAction.DefaultAllRoles, SecurityAction.ClearDefaultRoles],
        [SecurityAction.Grant, SecurityAction.Revoke],
        _ => [SecurityPermissionScope.Database, SecurityPermissionScope.Object, SecurityPermissionScope.Column,
            SecurityPermissionScope.Procedure, SecurityPermissionScope.Function, SecurityPermissionScope.Server],
        Scope => Scope switch
        {
            SecurityPermissionScope.Object => "Table or view",
            SecurityPermissionScope.Server => "Global",
            _ => Scope.ToString()
        },
        (_, _) => SecurityPrincipalKind.Account,
        Item => Item.Host is not null, Item => Item.Host is not null, _ => true,
        Item => Item.Kind == SecurityPrincipalKind.SqlLogin || (Item.Type != "Assigned role" &&
            Item.Details is "caching_sha2_password" or "mysql_native_password" or "sha256_password"));

    internal static SecurityOptions Logins { get; } = new("principals", false, false, false, "Disable login", "Enable login", "Disa_ble…", "_Enable…", 128,
        Database => Database is null ? [SecurityAction.CreateSqlLogin, SecurityAction.CreateWindowsLogin, SecurityAction.CreateRole] :
            [SecurityAction.CreateDatabaseUser, SecurityAction.CreateUserWithoutLogin, SecurityAction.CreateRole],
        [SecurityAction.AddRole, SecurityAction.RemoveRole], [SecurityAction.Grant, SecurityAction.Deny, SecurityAction.Revoke],
        Database => Database is null ? [SecurityPermissionScope.Server] : [SecurityPermissionScope.Database,
            SecurityPermissionScope.Schema, SecurityPermissionScope.Object, SecurityPermissionScope.Column],
        Scope => Scope.ToString(),
        (Action, Database) => Action switch
        {
            SecurityAction.CreateSqlLogin => SecurityPrincipalKind.SqlLogin,
            SecurityAction.CreateWindowsLogin => SecurityPrincipalKind.WindowsLogin,
            SecurityAction.CreateRole => Database is null ? SecurityPrincipalKind.ServerRole : SecurityPrincipalKind.DatabaseRole,
            _ => SecurityPrincipalKind.DatabaseUser
        },
        Item => Item.Kind is SecurityPrincipalKind.ServerRole or SecurityPrincipalKind.DatabaseRole && Item.Name != "public",
        _ => true, Item => Item.Type != "WINDOWS GROUP", Item => Item.Kind == SecurityPrincipalKind.SqlLogin);
}
