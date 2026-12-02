using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal sealed record SecurityOptions(
    string PrincipalLabel, bool UsesAccountHost, bool ChoosePermissionDatabase, bool SupportsRoleAdminOption,
    string DisableLabel, string EnableLabel, string DisableButton, string EnableButton, int? PasswordMaxLength,
    Func<string?, SecurityAction[]> CreateActions, SecurityAction[] RoleActions, SecurityAction[] PermissionActions,
    Func<string?, SecurityPermissionScope[]> PermissionScopes, Func<SecurityPermissionScope, string> ScopeLabel,
    Func<SecurityAction, string?, SecurityPrincipalKind> PrincipalKind, Func<SecurityPrincipal, bool> IsRoleChoice,
    Func<SecurityPrincipal, bool> CanManage, Func<SecurityPrincipal, bool> CanChangeStatus,
    Func<SecurityPrincipal, bool> CanChangePassword);
