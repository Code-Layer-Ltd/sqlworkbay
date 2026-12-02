using System.Data;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerCatalog
{
    public async Task<SecurityPrincipals> ListSecurityPrincipalsAsync(string? database, CancellationToken token)
    {
        string sql = database is null ? """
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
        var principals = await ReadAsync(database ?? "master", sql, null, row =>
        {
            string type = row.GetString(1);
            var kind = (database, type) switch
            {
                (null, "S") => SecurityPrincipalKind.SqlLogin,
                (null, "U" or "G") => SecurityPrincipalKind.WindowsLogin,
                (null, "R") => SecurityPrincipalKind.ServerRole,
                (_, "R") => SecurityPrincipalKind.DatabaseRole,
                (not null, "S" or "U" or "G" or "C" or "K" or "E" or "X") => SecurityPrincipalKind.DatabaseUser,
                _ => SecurityPrincipalKind.Other
            };
            return new SecurityPrincipal(row.GetString(0), kind, Type: row.GetString(2), Details: OptionalString(row, 3),
                Locked: database is null && type is "S" or "U" or "G" ? row.GetBoolean(4) : null,
                Protected: row.GetBoolean(5), Id: row.GetInt32(6), Identity: OptionalString(row, 7));
        }, token).ConfigureAwait(false);
        return new SecurityPrincipals(principals, "SQL Server shows the principals visible to the connected login.");
    }

    public async Task<SecurityDetails> ReadSecurityDetailsAsync(string? database, SecurityPrincipal principal, CancellationToken token)
    {
        if (principal.Id is not { } id)
        {
            throw new InvalidOperationException("Refresh the principal list before reading permissions.");
        }

        string principals = database is null ? "sys.server_principals" : "sys.database_principals";
        string memberships = database is null ? "sys.server_role_members" : "sys.database_role_members";
        string roleSql = $"""
            SELECT r.name, m.name
            FROM {memberships} AS rm
            JOIN {principals} AS r ON r.principal_id = rm.role_principal_id
            JOIN {principals} AS m ON m.principal_id = rm.member_principal_id
            JOIN {principals} AS selected ON selected.principal_id = @id AND selected.name = @name
                AND COALESCE(CONVERT(varchar(172), selected.sid, 2), '') = @identity
            WHERE rm.member_principal_id = selected.principal_id OR rm.role_principal_id = selected.principal_id
            ORDER BY r.name, m.name;
            """;
        string grantsSql = database is null ? """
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
        grantsSql += """

            WHERE selected.principal_id = @id AND selected.name = @name
                AND COALESCE(CONVERT(varchar(172), selected.sid, 2), '') = @identity
            ORDER BY p.class, p.major_id, p.minor_id, p.permission_name;
            """;

        string context = database ?? "master";
        var roles = await ReadAsync(context, roleSql, Configure, row => new SecurityMembership(row.GetString(0), row.GetString(1)),
            token).ConfigureAwait(false);
        var grants = await ReadAsync(context, grantsSql, Configure,
            row => new SecurityGrant(row.GetString(0), row.GetString(1), row.GetString(2), OptionalString(row, 3)), token).ConfigureAwait(false);
        return new SecurityDetails(roles, grants,
            "Shows visible explicit permissions and role memberships. Fixed roles, public, ownership, and Windows groups can add effective access.");

        void Configure(SqlCommand command)
        {
            command.Parameters.Add("@id", SqlDbType.Int).Value = id;
            command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = principal.Name;
            command.Parameters.Add("@identity", SqlDbType.VarChar, 172).Value = principal.Identity ?? "";
        }
    }

    public Task<IReadOnlyList<DatabaseObject>> ListSecurityObjectsAsync(string database, CancellationToken token) =>
        ReadAsync(database, $"""
            SELECT s.name, o.name, RTRIM(o.type)
            FROM sys.objects AS o JOIN sys.schemas AS s ON o.schema_id = s.schema_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('U','V',{ProcedureTypes},{FunctionTypes})
            ORDER BY s.name, o.name;
            """, null, row => new DatabaseObject(row.GetString(0), row.GetString(1), row.GetString(2) switch
        {
            "U" => DatabaseObjectKind.Table,
            "V" => DatabaseObjectKind.View,
            "P" or "PC" or "RF" or "X" => DatabaseObjectKind.Procedure,
            _ => DatabaseObjectKind.Function
        }, database), token);

    public async Task<IReadOnlyList<string>> ListPermissionChoicesAsync(string? database, SecurityPermissionScope scope, CancellationToken token)
    {
        string permissionClass = scope switch
        {
            SecurityPermissionScope.Server when database is null => "SERVER",
            SecurityPermissionScope.Database when database is not null => "DATABASE",
            SecurityPermissionScope.Schema when database is not null => "SCHEMA",
            SecurityPermissionScope.Object or SecurityPermissionScope.Column when database is not null => "OBJECT",
            _ => throw new InvalidOperationException("Choose a permission target in the selected database or server scope.")
        };
        var permissions = await ReadAsync(database ?? "master", """
            SELECT RTRIM(permission_name) FROM sys.fn_builtin_permissions(@class)
            WHERE class_desc = @class ORDER BY permission_name;
            """, command => command.Parameters.Add("@class", SqlDbType.NVarChar, 60).Value = permissionClass,
            row => row.GetString(0), token).ConfigureAwait(false);
        return scope == SecurityPermissionScope.Column
            ? permissions.Where(permission => permission is "SELECT" or "UPDATE" or "REFERENCES" or "UNMASK").ToArray()
            : permissions;
    }

    public async Task<SecurityStatement> BuildSecurityStatementAsync(string? database, SecurityChange change, CancellationToken token)
    {
        var principal = change.Principal;
        var kind = principal.Kind;
        bool server = database is null;
        ValidateSqlName(principal.Name);
        string name = SqlServerLanguage.QuoteIdentifier(principal.Name);
        string roleKind = server ? "SERVER ROLE" : "ROLE";
        var roleType = server ? SecurityPrincipalKind.ServerRole : SecurityPrincipalKind.DatabaseRole;
        bool isLogin = kind is SecurityPrincipalKind.SqlLogin or SecurityPrincipalKind.WindowsLogin;
        bool canToggle = isLogin && !principal.Protected && principal.Type != "WINDOWS GROUP";

        switch (change.Action)
        {
            case SecurityAction.CreateSqlLogin when server:
                return new SecurityStatement($"CREATE LOGIN {name} WITH PASSWORD = ", NeedsPassword: true);
            case SecurityAction.CreateWindowsLogin when server:
                return new SecurityStatement($"CREATE LOGIN {name} FROM WINDOWS");
            case SecurityAction.CreateDatabaseUser when !server && change.Related is { Kind: SecurityPrincipalKind.SqlLogin or SecurityPrincipalKind.WindowsLogin } login:
                ValidateSqlName(login.Name);
                return new SecurityStatement($"CREATE USER {name} FOR LOGIN {SqlServerLanguage.QuoteIdentifier(login.Name)}", ExpectedRelated: login);
            case SecurityAction.CreateUserWithoutLogin when !server:
                return new SecurityStatement($"CREATE USER {name} WITHOUT LOGIN");
            case SecurityAction.CreateRole:
                return new SecurityStatement($"CREATE {roleKind} {name}");
            case SecurityAction.DropPrincipal when !principal.Protected:
                string dropType = kind switch
                {
                    SecurityPrincipalKind.SqlLogin or SecurityPrincipalKind.WindowsLogin when server => "LOGIN",
                    SecurityPrincipalKind.DatabaseUser when !server => "USER",
                    SecurityPrincipalKind.ServerRole when server => "SERVER ROLE",
                    SecurityPrincipalKind.DatabaseRole when !server => "ROLE",
                    _ => throw new InvalidOperationException("This principal cannot be dropped here.")
                };
                return new SecurityStatement($"DROP {dropType} {name}", ExpectedPrincipal: principal);
            case SecurityAction.Disable when server && canToggle:
                return new SecurityStatement($"ALTER LOGIN {name} DISABLE", ExpectedPrincipal: principal);
            case SecurityAction.Enable when server && canToggle:
                return new SecurityStatement($"ALTER LOGIN {name} ENABLE", ExpectedPrincipal: principal);
            case SecurityAction.SetPassword when server && kind == SecurityPrincipalKind.SqlLogin && !principal.Protected:
                return new SecurityStatement($"ALTER LOGIN {name} WITH PASSWORD = ", NeedsPassword: true, ExpectedPrincipal: principal);
            case SecurityAction.AddRole or SecurityAction.RemoveRole when change.Related is { } role && role.Kind == roleType &&
                                                                          role.Name != "public" && role.Name != principal.Name:
                ValidateSqlName(role.Name);
                string membership = change.Action == SecurityAction.AddRole ? "ADD" : "DROP";
                return new SecurityStatement($"ALTER {roleKind} {SqlServerLanguage.QuoteIdentifier(role.Name)} {membership} MEMBER {name}",
                    ExpectedPrincipal: principal, ExpectedRelated: role);
            case SecurityAction.Grant or SecurityAction.Deny or SecurityAction.Revoke when change.Target is { } target:
                string access = SqlServerPermissionTarget(database, target);
                var permissions = await ListPermissionChoicesAsync(database, target.Scope, token).ConfigureAwait(false);
                if (change.Permission is not { } permission || !permissions.Contains(permission, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException("Choose a permission supported for this target.");
                }
                string preposition = change.Action == SecurityAction.Revoke ? "FROM" : "TO";
                string option = change.Action == SecurityAction.Grant && change.WithOption ? " WITH GRANT OPTION" : "";
                return new SecurityStatement($"{change.Action.ToString().ToUpperInvariant()} {permission}{access} {preposition} {name}{option}",
                    ExpectedPrincipal: principal);
            default:
                throw new InvalidOperationException("This change is unavailable for the selected principal and scope.");
        }
    }

    public async Task ExecuteSecurityStatementAsync(string? database, SecurityStatement statement, string? password, CancellationToken token)
    {
        if (statement.NeedsPassword && (string.IsNullOrEmpty(password) || password.Length > 128 || password.Contains('\0')))
        {
            throw new InvalidOperationException("Enter a password of 1–128 characters.");
        }

        await using var connection = SqlServerSession.CreateConnection(options, database ?? "master");
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = new SqlCommand { Connection = connection, CommandTimeout = 30 };
        string sql = Guard(statement.ExpectedPrincipal, "target", database is null);
        sql += Guard(statement.ExpectedRelated, "related", database is null ||
            statement.ExpectedRelated?.Kind is SecurityPrincipalKind.SqlLogin or SecurityPrincipalKind.WindowsLogin);
        if (statement.NeedsPassword)
        {
            sql += "DECLARE @change nvarchar(max) = @prefix + N'N' + QUOTENAME(@password, N''''); EXEC sp_executesql @change;";
            command.Parameters.Add("@prefix", SqlDbType.NVarChar, -1).Value = statement.Sql;
            command.Parameters.Add("@password", SqlDbType.NVarChar, 128).Value = password!;
        }
        else
        {
            sql += statement.Sql + ";";
        }

        command.CommandText = sql;
        try
        {
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        catch (SqlException) when (statement.NeedsPassword && token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (SqlException exception) when (statement.NeedsPassword)
        {
            throw new InvalidOperationException(exception.Number switch
            {
                15118 => "SQL Server rejected the password under its password policy.",
                50000 => "The selected principal changed. Refresh the list and review the change again.",
                _ => $"The password change could not be confirmed. SQL Server error {exception.Number}. Refresh the list before retrying."
            });
        }

        string Guard(SecurityPrincipal? expected, string prefix, bool server)
        {
            if (expected?.Id is not int id)
            {
                return "";
            }
            command.Parameters.Add($"@{prefix}Id", SqlDbType.Int).Value = id;
            command.Parameters.Add($"@{prefix}Name", SqlDbType.NVarChar, 128).Value = expected.Name;
            command.Parameters.Add($"@{prefix}Sid", SqlDbType.VarChar, 172).Value = expected.Identity ?? "";
            string catalog = server ? "master.sys.server_principals" : "sys.database_principals";
            return $"""
                IF NOT EXISTS (SELECT 1 FROM {catalog} WHERE principal_id = @{prefix}Id AND name = @{prefix}Name
                    AND COALESCE(CONVERT(varchar(172), sid, 2), '') = @{prefix}Sid)
                    THROW 50000, 'The selected principal changed. Refresh the list and review the change again.', 1;

                """;
        }
    }

    private static string SqlServerPermissionTarget(string? database, SecurityPermissionTarget target)
    {
        return target.Scope switch
        {
            SecurityPermissionScope.Server when database is null => "",
            SecurityPermissionScope.Database when database is not null && target.Database == database => "",
            SecurityPermissionScope.Schema when database is not null && target.Database == database && target.Schema is { Length: > 0 } schema
                => $" ON SCHEMA::{SqlServerLanguage.QuoteIdentifier(schema)}",
            SecurityPermissionScope.Object when database is not null && target.Object is { } item && item.Database == database
                => $" ON OBJECT::{SqlServerLanguage.QualifiedName(item with { Database = null })}",
            SecurityPermissionScope.Column when database is not null && target.Object is { Kind: DatabaseObjectKind.Table or DatabaseObjectKind.View } item &&
                                                item.Database == database && target.Column is { Length: > 0 } column
                => $" ON OBJECT::{SqlServerLanguage.QualifiedName(item with { Database = null })} ({SqlServerLanguage.QuoteIdentifier(column)})",
            _ => throw new InvalidOperationException("Choose a permission target in the current scope.")
        };
    }

    private static void ValidateSqlName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Contains('\0'))
        {
            throw new InvalidOperationException("Enter a name of 1–128 characters.");
        }
    }
}
