namespace SqlWorkbay.Core;

public enum SecurityPrincipalKind { Account, SqlLogin, WindowsLogin, ServerRole, DatabaseUser, DatabaseRole, Other }

public sealed record SecurityPrincipal(string Name, SecurityPrincipalKind Kind, string? Host = null, string? Type = null,
    string? Details = null, bool? Locked = null, bool Protected = false, int? Id = null, string? Identity = null)
{
    public string DisplayName => Host is null ? Name : $"{(Name.Length == 0 ? "(anonymous)" : Name)}@{Host}";
    public string Status => (Kind, Locked) switch
    {
        (_, null) => "",
        (SecurityPrincipalKind.Account, true) => "Locked",
        (SecurityPrincipalKind.Account, false) => "Unlocked",
        (_, true) => "Disabled",
        _ => "Enabled"
    };
}

public sealed record SecurityPrincipals(IReadOnlyList<SecurityPrincipal> Items, string? Note = null);

public sealed record SecurityMembership(string Role, string Member, string? Options = null);

public sealed record SecurityGrant(string Permission, string? Target = null, string? State = null, string? Grantor = null);

public sealed record SecurityDetails(IReadOnlyList<SecurityMembership> Memberships, IReadOnlyList<SecurityGrant> Grants, string? Note = null);

public enum SecurityPermissionScope { Server, Database, Schema, Object, Column, Procedure, Function }

public sealed record SecurityPermissionTarget(SecurityPermissionScope Scope, string? Database = null, string? Schema = null,
    DatabaseObject? Object = null, string? Column = null);

public enum SecurityAction
{
    CreateAccount, CreateSqlLogin, CreateWindowsLogin, CreateDatabaseUser, CreateUserWithoutLogin, CreateRole,
    DropPrincipal, Disable, Enable, SetPassword, AddRole, RemoveRole, DefaultAllRoles, ClearDefaultRoles,
    Grant, Deny, Revoke
}

public sealed record SecurityChange(SecurityAction Action, SecurityPrincipal Principal, SecurityPrincipal? Related = null,
    SecurityPermissionTarget? Target = null, string? Permission = null, bool WithOption = false);

public sealed record SecurityStatement(string Sql, bool NeedsPassword = false, SecurityPrincipal? ExpectedPrincipal = null,
    SecurityPrincipal? ExpectedRelated = null, bool? PartialRevokes = null, string? Note = null)
{
    public string Preview => Sql + (NeedsPassword ? "<password hidden>;" : ";");
}
