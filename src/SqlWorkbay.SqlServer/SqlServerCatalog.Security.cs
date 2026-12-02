using System.Data;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    public async Task<SecurityPrincipals> ListSecurityPrincipalsAsync(string? Database, CancellationToken Token)
    {
        string Sql = Database is null ? """
            SELECT p.name, RTRIM(p.type), REPLACE(p.type_desc, '_', ' '), p.default_database_name,
                p.is_disabled, CAST(CASE WHEN p.principal_id = 1 OR p.name = N'public' OR p.is_fixed_role = 1
                    OR p.sid = SUSER_SID() OR p.name LIKE N'##MS[_]%' THEN 1 ELSE 0 END AS bit),
                p.principal_id, CONVERT(varchar(172), p.sid, 2)
            FROM sys.server_principals AS p ORDER BY p.name;
            """ : """
            SELECT p.name, RTRIM(p.type), REPLACE(p.type_desc, '_', ' '),
                NULLIF(CONCAT_WS(N' · ', l.name COLLATE DATABASE_DEFAULT, p.default_schema_name COLLATE DATABASE_DEFAULT), N''),
                CAST(NULL AS bit), CAST(CASE WHEN p.principal_id <= 4 OR p.is_fixed_role = 1
                    OR p.name = N'public' OR p.principal_id = USER_ID() THEN 1 ELSE 0 END AS bit),
                p.principal_id, CONVERT(varchar(172), p.sid, 2)
            FROM sys.database_principals AS p
            LEFT JOIN master.sys.server_principals AS l ON p.sid = l.sid AND p.type IN ('S','U','G','E','X')
                AND p.authentication_type IN (1, 3, 4)
            ORDER BY p.name;
            """;
        var Principals = await ReadAsync(Database ?? "master", Sql, null, Row =>
        {
            string Type = Row.GetString(1);
            var Kind = (database: Database, type: Type) switch
            {
                (null, "S") => SecurityPrincipalKind.SqlLogin,
                (null, "U" or "G") => SecurityPrincipalKind.WindowsLogin,
                (null, "R") => SecurityPrincipalKind.ServerRole,
                (_, "R") => SecurityPrincipalKind.DatabaseRole,
                (not null, "S" or "U" or "G" or "C" or "K" or "E" or "X") => SecurityPrincipalKind.DatabaseUser,
                _ => SecurityPrincipalKind.Other
            };
            return new SecurityPrincipal(Row.GetString(0), Kind, Type: Row.GetString(2), Details: OptionalString(Row, 3),
                Locked: Database is null && Type is "S" or "U" or "G" ? Row.GetBoolean(4) : null,
                Protected: Row.GetBoolean(5), Id: Row.GetInt32(6), Identity: OptionalString(Row, 7));
        }, Token).ConfigureAwait(false);
        return new SecurityPrincipals(Principals, "SQL Server shows the principals visible to the connected login.");
    }

    public async Task<SecurityDetails> ReadSecurityDetailsAsync(string? Database, SecurityPrincipal Principal, CancellationToken Token)
    {
        if (Principal.Id is not { } Id)
        {
            throw new InvalidOperationException("Refresh the principal list before reading permissions.");
        }

        string Principals = Database is null ? "sys.server_principals" : "sys.database_principals";
        string Memberships = Database is null ? "sys.server_role_members" : "sys.database_role_members";
        string RoleSql = $"""
            SELECT r.name, m.name
            FROM {Memberships} AS rm
            JOIN {Principals} AS r ON r.principal_id = rm.role_principal_id
            JOIN {Principals} AS m ON m.principal_id = rm.member_principal_id
            JOIN {Principals} AS selected ON selected.principal_id = @id AND selected.name = @name
                AND COALESCE(CONVERT(varchar(172), selected.sid, 2), '') = @identity
            WHERE rm.member_principal_id = selected.principal_id OR rm.role_principal_id = selected.principal_id
            ORDER BY r.name, m.name;
            """;
        string GrantsSql = Database is null ? """
            SELECT p.permission_name,
                CASE p.class WHEN 100 THEN N'Server'
                    WHEN 101 THEN COALESCE(QUOTENAME(t.name) COLLATE DATABASE_DEFAULT, CONCAT(p.class_desc COLLATE DATABASE_DEFAULT, N' #', p.major_id))
                    WHEN 105 THEN COALESCE(QUOTENAME(e.name) COLLATE DATABASE_DEFAULT, CONCAT(p.class_desc COLLATE DATABASE_DEFAULT, N' #', p.major_id))
                    ELSE CONCAT(p.class_desc COLLATE DATABASE_DEFAULT, N' #', p.major_id) END,
                REPLACE(p.state_desc, '_', ' '), g.name
            FROM sys.server_permissions AS p
            JOIN sys.server_principals AS selected ON selected.principal_id = p.grantee_principal_id
            LEFT JOIN sys.server_principals AS g ON g.principal_id = p.grantor_principal_id
            LEFT JOIN sys.server_principals AS t ON p.class = 101 AND t.principal_id = p.major_id
            LEFT JOIN sys.endpoints AS e ON p.class = 105 AND e.endpoint_id = p.major_id
            """ : """
            SELECT p.permission_name,
                CASE p.class WHEN 0 THEN QUOTENAME(DB_NAME()) COLLATE DATABASE_DEFAULT
                    WHEN 1 THEN CONCAT(
                        COALESCE(QUOTENAME(OBJECT_SCHEMA_NAME(p.major_id)) COLLATE DATABASE_DEFAULT + N'.' +
                            QUOTENAME(OBJECT_NAME(p.major_id)) COLLATE DATABASE_DEFAULT, CONCAT(N'OBJECT #', p.major_id)),
                        CASE WHEN p.minor_id = 0 THEN N'' ELSE CONCAT(N' (',
                            COALESCE(QUOTENAME(COL_NAME(p.major_id, p.minor_id)) COLLATE DATABASE_DEFAULT,
                                CONCAT(N'COLUMN #', p.minor_id)), N')') END)
                    WHEN 3 THEN COALESCE(QUOTENAME(SCHEMA_NAME(p.major_id)) COLLATE DATABASE_DEFAULT,
                        CONCAT(p.class_desc COLLATE DATABASE_DEFAULT, N' #', p.major_id))
                    WHEN 4 THEN COALESCE(QUOTENAME(USER_NAME(p.major_id)) COLLATE DATABASE_DEFAULT,
                        CONCAT(p.class_desc COLLATE DATABASE_DEFAULT, N' #', p.major_id))
                    ELSE CONCAT(p.class_desc COLLATE DATABASE_DEFAULT, N' #', p.major_id) END,
                REPLACE(p.state_desc, '_', ' '), g.name
            FROM sys.database_permissions AS p
            JOIN sys.database_principals AS selected ON selected.principal_id = p.grantee_principal_id
            LEFT JOIN sys.database_principals AS g ON g.principal_id = p.grantor_principal_id
            """;
        GrantsSql += """

            WHERE selected.principal_id = @id AND selected.name = @name
                AND COALESCE(CONVERT(varchar(172), selected.sid, 2), '') = @identity
            ORDER BY p.class, p.major_id, p.minor_id, p.permission_name;
            """;

        string Context = Database ?? "master";
        var Roles = await ReadAsync(Context, RoleSql, Configure, Row => new SecurityMembership(Row.GetString(0), Row.GetString(1)),
            Token).ConfigureAwait(false);
        var Grants = await ReadAsync(Context, GrantsSql, Configure,
            Row => new SecurityGrant(Row.GetString(0), Row.GetString(1), Row.GetString(2), OptionalString(Row, 3)), Token).ConfigureAwait(false);
        return new SecurityDetails(Roles, Grants,
            "Shows visible explicit permissions and role memberships. Fixed roles, public, ownership, and Windows groups can add effective access.");

        void Configure(SqlCommand Command)
        {
            Command.Parameters.Add("@id", SqlDbType.Int).Value = Id;
            Command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = Principal.Name;
            Command.Parameters.Add("@identity", SqlDbType.VarChar, 172).Value = Principal.Identity ?? "";
        }
    }

    public Task<IReadOnlyList<DatabaseObject>> ListSecurityObjectsAsync(string Database, CancellationToken Token) =>
        ReadAsync(Database, $"""
            SELECT s.name, o.name, RTRIM(o.type)
            FROM sys.objects AS o JOIN sys.schemas AS s ON o.schema_id = s.schema_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('U','V',{ProcedureTypes},{FunctionTypes})
            ORDER BY s.name, o.name;
            """, null, Row => new DatabaseObject(Row.GetString(0), Row.GetString(1), Row.GetString(2) switch
        {
            "U" => DatabaseObjectKind.Table,
            "V" => DatabaseObjectKind.View,
            "P" or "PC" or "RF" or "X" => DatabaseObjectKind.Procedure,
            _ => DatabaseObjectKind.Function
        }, Database), Token);

    public async Task<IReadOnlyList<string>> ListPermissionChoicesAsync(string? Database, SecurityPermissionScope Scope, CancellationToken Token)
    {
        string PermissionClass = Scope switch
        {
            SecurityPermissionScope.Server when Database is null => "SERVER",
            SecurityPermissionScope.Database when Database is not null => "DATABASE",
            SecurityPermissionScope.Schema when Database is not null => "SCHEMA",
            SecurityPermissionScope.Object or SecurityPermissionScope.Column when Database is not null => "OBJECT",
            _ => throw new InvalidOperationException("Choose a permission target in the selected database or server scope.")
        };
        var Permissions = await ReadAsync(Database ?? "master", """
            SELECT RTRIM(permission_name) FROM sys.fn_builtin_permissions(@class)
            WHERE class_desc = @class ORDER BY permission_name;
            """, Command => Command.Parameters.Add("@class", SqlDbType.NVarChar, 60).Value = PermissionClass,
            Row => Row.GetString(0), Token).ConfigureAwait(false);
        return Scope == SecurityPermissionScope.Column
            ? Permissions.Where(Permission => Permission is "SELECT" or "UPDATE" or "REFERENCES" or "UNMASK").ToArray()
            : Permissions;
    }

    public async Task<SecurityStatement> BuildSecurityStatementAsync(string? Database, SecurityChange Change, CancellationToken Token)
    {
        var Principal = Change.Principal;
        var Kind = Principal.Kind;
        bool Server = Database is null;
        ValidateSqlName(Principal.Name);
        string Name = SqlServerLanguage.QuoteIdentifier(Principal.Name);
        string RoleKind = Server ? "SERVER ROLE" : "ROLE";
        var RoleType = Server ? SecurityPrincipalKind.ServerRole : SecurityPrincipalKind.DatabaseRole;
        bool IsLogin = Kind is SecurityPrincipalKind.SqlLogin or SecurityPrincipalKind.WindowsLogin;
        bool CanToggle = IsLogin && !Principal.Protected && Principal.Type != "WINDOWS GROUP";

        switch (Change.Action)
        {
            case SecurityAction.CreateSqlLogin when Server:
                return new SecurityStatement($"CREATE LOGIN {Name} WITH PASSWORD = ", NeedsPassword: true);
            case SecurityAction.CreateWindowsLogin when Server:
                return new SecurityStatement($"CREATE LOGIN {Name} FROM WINDOWS");
            case SecurityAction.CreateDatabaseUser when !Server && Change.Related is { Kind: SecurityPrincipalKind.SqlLogin or SecurityPrincipalKind.WindowsLogin } Login:
                ValidateSqlName(Login.Name);
                return new SecurityStatement($"CREATE USER {Name} FOR LOGIN {SqlServerLanguage.QuoteIdentifier(Login.Name)}", ExpectedRelated: Login);
            case SecurityAction.CreateUserWithoutLogin when !Server:
                return new SecurityStatement($"CREATE USER {Name} WITHOUT LOGIN");
            case SecurityAction.CreateRole:
                return new SecurityStatement($"CREATE {RoleKind} {Name}");
            case SecurityAction.DropPrincipal when !Principal.Protected:
                string DropType = Kind switch
                {
                    SecurityPrincipalKind.SqlLogin or SecurityPrincipalKind.WindowsLogin when Server => "LOGIN",
                    SecurityPrincipalKind.DatabaseUser when !Server => "USER",
                    SecurityPrincipalKind.ServerRole when Server => "SERVER ROLE",
                    SecurityPrincipalKind.DatabaseRole when !Server => "ROLE",
                    _ => throw new InvalidOperationException("This principal cannot be dropped here.")
                };
                return new SecurityStatement($"DROP {DropType} {Name}", ExpectedPrincipal: Principal);
            case SecurityAction.Disable when Server && CanToggle:
                return new SecurityStatement($"ALTER LOGIN {Name} DISABLE", ExpectedPrincipal: Principal);
            case SecurityAction.Enable when Server && CanToggle:
                return new SecurityStatement($"ALTER LOGIN {Name} ENABLE", ExpectedPrincipal: Principal);
            case SecurityAction.SetPassword when Server && Kind == SecurityPrincipalKind.SqlLogin && !Principal.Protected:
                return new SecurityStatement($"ALTER LOGIN {Name} WITH PASSWORD = ", NeedsPassword: true, ExpectedPrincipal: Principal);
            case SecurityAction.AddRole or SecurityAction.RemoveRole when Change.Related is { } Role && Role.Kind == RoleType &&
                                                                          Role.Name != "public" && Role.Name != Principal.Name:
                ValidateSqlName(Role.Name);
                string Membership = Change.Action == SecurityAction.AddRole ? "ADD" : "DROP";
                return new SecurityStatement($"ALTER {RoleKind} {SqlServerLanguage.QuoteIdentifier(Role.Name)} {Membership} MEMBER {Name}",
                    ExpectedPrincipal: Principal, ExpectedRelated: Role);
            case SecurityAction.Grant or SecurityAction.Deny or SecurityAction.Revoke when Change.Target is { } Target:
                string Access = SqlServerPermissionTarget(Database, Target);
                var Permissions = await ListPermissionChoicesAsync(Database, Target.Scope, Token).ConfigureAwait(false);
                if (Change.Permission is not { } Permission || !Permissions.Contains(Permission, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException("Choose a permission supported for this target.");
                }
                string Preposition = Change.Action == SecurityAction.Revoke ? "FROM" : "TO";
                string Option = Change.Action == SecurityAction.Grant && Change.WithOption ? " WITH GRANT OPTION" : "";
                return new SecurityStatement($"{Change.Action.ToString().ToUpperInvariant()} {Permission}{Access} {Preposition} {Name}{Option}",
                    ExpectedPrincipal: Principal);
            default:
                throw new InvalidOperationException("This change is unavailable for the selected principal and scope.");
        }
    }

    public async Task ExecuteSecurityStatementAsync(string? Database, SecurityStatement Statement, string? Password, CancellationToken Token)
    {
        if (Statement.NeedsPassword && (string.IsNullOrEmpty(Password) || Password.Length > 128 || Password.Contains('\0')))
        {
            throw new InvalidOperationException("Enter a password of 1–128 characters.");
        }

        await using var ConnectionValue = SqlServerSession.CreateConnection(OptionsArgument, Database ?? "master");
        await ConnectionValue.OpenAsync(Token).ConfigureAwait(false);
        await using var Command = new SqlCommand { Connection = ConnectionValue, CommandTimeout = 30 };
        string Sql = Guard(Statement.ExpectedPrincipal, "target", Database is null);
        Sql += Guard(Statement.ExpectedRelated, "related", Database is null ||
            Statement.ExpectedRelated?.Kind is SecurityPrincipalKind.SqlLogin or SecurityPrincipalKind.WindowsLogin);
        if (Statement.NeedsPassword)
        {
            Sql += "DECLARE @change nvarchar(max) = @prefix + N'N' + QUOTENAME(@password, N''''); EXEC sp_executesql @change;";
            Command.Parameters.Add("@prefix", SqlDbType.NVarChar, -1).Value = Statement.Sql;
            Command.Parameters.Add("@password", SqlDbType.NVarChar, 128).Value = Password!;
        }
        else
        {
            Sql += Statement.Sql + ";";
        }

        Command.CommandText = Sql;
        try
        {
            await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
        }
        catch (SqlException) when (Statement.NeedsPassword && Token.IsCancellationRequested)
        {
            throw new OperationCanceledException(Token);
        }
        catch (SqlException Exception) when (Statement.NeedsPassword)
        {
            throw new InvalidOperationException(Exception.Number switch
            {
                15118 => "SQL Server rejected the password under its password policy.",
                50000 => "The selected principal changed. Refresh the list and review the change again.",
                _ => $"The password change could not be confirmed. SQL Server error {Exception.Number}. Refresh the list before retrying."
            });
        }

        string Guard(SecurityPrincipal? Expected, string Prefix, bool Server)
        {
            if (Expected?.Id is not int Id)
            {
                return "";
            }
            Command.Parameters.Add($"@{Prefix}Id", SqlDbType.Int).Value = Id;
            Command.Parameters.Add($"@{Prefix}Name", SqlDbType.NVarChar, 128).Value = Expected.Name;
            Command.Parameters.Add($"@{Prefix}Sid", SqlDbType.VarChar, 172).Value = Expected.Identity ?? "";
            string Catalog = Server ? "master.sys.server_principals" : "sys.database_principals";
            return $"""
                IF NOT EXISTS (SELECT 1 FROM {Catalog} WHERE principal_id = @{Prefix}Id AND name = @{Prefix}Name
                    AND COALESCE(CONVERT(varchar(172), sid, 2), '') = @{Prefix}Sid)
                    THROW 50000, 'The selected principal changed. Refresh the list and review the change again.', 1;

                """;
        }
    }

    private static string SqlServerPermissionTarget(string? TargetDatabase, SecurityPermissionTarget Target)
    {
        return Target.Scope switch
        {
            SecurityPermissionScope.Server when TargetDatabase is null => "",
            SecurityPermissionScope.Database when TargetDatabase is not null && Target.Database == TargetDatabase => "",
            SecurityPermissionScope.Schema when TargetDatabase is not null && Target.Database == TargetDatabase && Target.Schema is { Length: > 0 } Schema
                => $" ON SCHEMA::{SqlServerLanguage.QuoteIdentifier(Schema)}",
            SecurityPermissionScope.Object when TargetDatabase is not null && Target.Object is { } Item && Item.Database == TargetDatabase
                => $" ON OBJECT::{SqlServerLanguage.QualifiedName(Item with { Database = null })}",
            SecurityPermissionScope.Column when TargetDatabase is not null && Target.Object is { Kind: DatabaseObjectKind.Table or DatabaseObjectKind.View } Item &&
                                                Item.Database == TargetDatabase && Target.Column is { Length: > 0 } Column
                => $" ON OBJECT::{SqlServerLanguage.QualifiedName(Item with { Database = null })} ({SqlServerLanguage.QuoteIdentifier(Column)})",
            _ => throw new InvalidOperationException("Choose a permission target in the current scope.")
        };
    }

    private static void ValidateSqlName(string Name)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 128 || Name.Contains('\0'))
        {
            throw new InvalidOperationException("Enter a name of 1–128 characters.");
        }
    }
}
