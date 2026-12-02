using System.Text;
using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog
{
    public async Task<SecurityPrincipals> ListSecurityPrincipalsAsync(CancellationToken token)
    {
        IReadOnlyList<SecurityPrincipal> accounts;
        try
        {
            accounts = await ReadMetadataAsync("""
                SELECT User, Host, plugin, account_locked,
                    CAST(CURRENT_USER() AS BINARY) = CAST(CONCAT(User, '@', Host) AS BINARY)
                FROM mysql.user ORDER BY User, Host;
                """, null, row =>
            {
                string user = row.GetString(0);
                string host = row.GetString(1);
                bool system = host == "localhost" && user is "mysql.infoschema" or "mysql.session" or "mysql.sys";
                return new SecurityPrincipal(user, SecurityPrincipalKind.Account, host, "Account", row.GetString(2),
                    row.GetString(3) == "Y", system || row.GetBoolean(4));
            }, token).ConfigureAwait(false);
        }
        catch (MySqlException exception) when (IsAccessDenied(exception))
        {
            var current = await ReadMetadataAsync("SELECT CURRENT_USER();", null,
                row => new SecurityPrincipal(row.GetString(0), SecurityPrincipalKind.Account, Type: "Connected account", Protected: true),
                token).ConfigureAwait(false);
            return new SecurityPrincipals(current, "Only the connected account is visible. Listing other accounts requires access to mysql.user.");
        }

        const string note = "MySQL stores users and roles as accounts. Accounts currently granted as roles are marked Assigned role.";
        try
        {
            var assignments = await ReadMetadataAsync("SELECT DISTINCT FROM_USER, FROM_HOST FROM mysql.role_edges;", null,
                row => (Name: row.GetString(0), Host: row.GetString(1)), token).ConfigureAwait(false);
            var roles = assignments.ToHashSet();
            return new SecurityPrincipals(accounts.Select(account => roles.Contains((account.Name, account.Host!))
                ? account with { Type = "Assigned role" } : account).ToArray(), note);
        }
        catch (MySqlException exception) when (IsAccessDenied(exception))
        {
            return new SecurityPrincipals(accounts, "Role assignments require visibility of mysql.role_edges.");
        }
    }

    public async Task<SecurityDetails> ReadSecurityDetailsAsync(SecurityPrincipal principal, CancellationToken token)
    {
        const string direct = "Shows explicit grant statements. Active or mandatory roles may add effective access.";
        if (principal.Host is null)
        {
            var own = await ReadMetadataAsync("SHOW GRANTS;", null, row => new SecurityGrant(row.GetString(0)), token).ConfigureAwait(false);
            return new SecurityDetails([], own, $"The role catalog is unavailable. {direct}");
        }

        IReadOnlyList<SecurityGrant> grants = [];
        IReadOnlyList<SecurityMembership> memberships = [];
        string note = direct;
        try
        {
            grants = await ReadMetadataAsync($"SHOW GRANTS FOR {AccountName(principal)};", null,
                row => new SecurityGrant(row.GetString(0)), token).ConfigureAwait(false);
        }
        catch (MySqlException exception) when (IsAccessDenied(exception))
        {
            note += " The server withheld grant statements for this account.";
        }

        try
        {
            memberships = await ReadMetadataAsync("""
                SELECT e.FROM_USER, e.FROM_HOST, e.TO_USER, e.TO_HOST,
                    e.WITH_ADMIN_OPTION, d.DEFAULT_ROLE_USER IS NOT NULL
                FROM mysql.role_edges AS e
                LEFT JOIN mysql.default_roles AS d ON d.DEFAULT_ROLE_USER = e.FROM_USER AND d.DEFAULT_ROLE_HOST = e.FROM_HOST
                    AND d.USER = e.TO_USER AND d.HOST = e.TO_HOST
                WHERE (CAST(e.TO_USER AS BINARY) = UNHEX(?user) AND CAST(e.TO_HOST AS BINARY) = UNHEX(?host))
                    OR (CAST(e.FROM_USER AS BINARY) = UNHEX(?user) AND CAST(e.FROM_HOST AS BINARY) = UNHEX(?host))
                ORDER BY e.FROM_USER, e.FROM_HOST, e.TO_USER, e.TO_HOST;
                """, command =>
            {
                command.Parameters.AddWithValue("user", Convert.ToHexString(Encoding.UTF8.GetBytes(principal.Name)));
                command.Parameters.AddWithValue("host", Convert.ToHexString(Encoding.UTF8.GetBytes(principal.Host)));
            }, row =>
            {
                string role = AccountName(row.GetString(0), row.GetString(1));
                string member = AccountName(row.GetString(2), row.GetString(3));
                string? membership = (row.GetBoolean(5), row.GetString(4) == "Y") switch
                {
                    (true, true) => "Default · Admin option",
                    (true, false) => "Default",
                    (false, true) => "Admin option",
                    _ => null
                };
                return new SecurityMembership(role, member, membership);
            }, token).ConfigureAwait(false);
        }
        catch (MySqlException exception) when (IsAccessDenied(exception))
        {
            note += " Role memberships require visibility of mysql.role_edges and mysql.default_roles.";
        }
        return new SecurityDetails(memberships, grants, note);
    }

    public async Task<IReadOnlyList<string>> ListPermissionChoicesAsync(SecurityPermissionScope scope, CancellationToken token)
    {
        if (scope != SecurityPermissionScope.Server)
        {
            return scope switch
            {
                SecurityPermissionScope.Database => ["ALTER", "ALTER ROUTINE", "CREATE", "CREATE ROUTINE",
                    "CREATE TEMPORARY TABLES", "CREATE VIEW", "DELETE", "DROP", "EVENT", "EXECUTE", "INDEX",
                    "INSERT", "LOCK TABLES", "REFERENCES", "SELECT", "SHOW VIEW", "TRIGGER", "UPDATE"],
                SecurityPermissionScope.Object => ["ALTER", "CREATE", "CREATE VIEW", "DELETE", "DROP", "INDEX",
                    "INSERT", "REFERENCES", "SELECT", "SHOW VIEW", "TRIGGER", "UPDATE"],
                SecurityPermissionScope.Column => ["INSERT", "REFERENCES", "SELECT", "UPDATE"],
                SecurityPermissionScope.Procedure or SecurityPermissionScope.Function => ["ALTER ROUTINE", "EXECUTE"],
                _ => throw new InvalidOperationException("Choose a supported MySQL privilege scope.")
            };
        }
        var choices = await ReadMetadataAsync("SHOW PRIVILEGES;", null, row => row.GetString(0).ToUpperInvariant(), token)
            .ConfigureAwait(false);
        return choices.Where(choice => choice is not ("GRANT OPTION" or "PROXY" or "USAGE") &&
            choice.All(character => char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character) || character is ' ' or '_'))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    public async Task<SecurityStatement> BuildSecurityStatementAsync(SecurityChange change, CancellationToken token)
    {
        var principal = change.Principal;
        string account = AccountName(principal);
        if (change.Action is SecurityAction.CreateAccount or SecurityAction.CreateRole &&
            (string.IsNullOrWhiteSpace(principal.Name) || principal.Name.Length > 32 || principal.Host!.Length > 255))
        {
            throw new InvalidOperationException("Enter a user or role name of 1–32 characters and a host of up to 255 characters.");
        }

        switch (change.Action)
        {
            case SecurityAction.CreateAccount:
                return new SecurityStatement($"CREATE USER {account} IDENTIFIED BY ", NeedsPassword: true);
            case SecurityAction.CreateRole:
                return new SecurityStatement($"CREATE ROLE {account}");
            case SecurityAction.DropPrincipal when !principal.Protected:
                return new SecurityStatement($"DROP USER {account}");
            case SecurityAction.Disable when !principal.Protected:
                return new SecurityStatement($"ALTER USER {account} ACCOUNT LOCK");
            case SecurityAction.Enable when !principal.Protected:
                return new SecurityStatement($"ALTER USER {account} ACCOUNT UNLOCK");
            case SecurityAction.SetPassword when !principal.Protected && principal.Details is
                "caching_sha2_password" or "mysql_native_password" or "sha256_password":
                return new SecurityStatement($"SET PASSWORD FOR {account} = ", NeedsPassword: true);
            case SecurityAction.AddRole or SecurityAction.RemoveRole when change.Related is { } role:
                string roleName = AccountName(role);
                if (roleName == account)
                {
                    throw new InvalidOperationException("Choose a different account as the role.");
                }
                return change.Action == SecurityAction.AddRole
                    ? new SecurityStatement($"GRANT {roleName} TO {account}{(change.WithOption ? " WITH ADMIN OPTION" : "")}")
                    : new SecurityStatement($"REVOKE {roleName} FROM {account}");
            case SecurityAction.DefaultAllRoles:
                return new SecurityStatement($"SET DEFAULT ROLE ALL TO {account}");
            case SecurityAction.ClearDefaultRoles:
                return new SecurityStatement($"SET DEFAULT ROLE NONE TO {account}");
            case SecurityAction.Grant or SecurityAction.Revoke when change.Target is { } target:
                var choices = await ListPermissionChoicesAsync(target.Scope, token).ConfigureAwait(false);
                if (change.Permission is not { } permission || !choices.Contains(permission, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException("Choose a privilege supported for this target.");
                }
                bool? partialRevokes = target.Scope == SecurityPermissionScope.Database
                    ? await ReadPartialRevokesAsync(token).ConfigureAwait(false) : null;
                var (privilege, resource) = MySqlPermissionTarget(target, permission, partialRevokes == true);
                bool grant = change.Action == SecurityAction.Grant;
                string sql = grant
                    ? $"GRANT {privilege} ON {resource} TO {account}{(change.WithOption ? " WITH GRANT OPTION" : "")}"
                    : $"REVOKE {privilege} ON {resource} FROM {account}";
                return new SecurityStatement(sql, PartialRevokes: partialRevokes, Note: !grant && partialRevokes == true
                    ? "This server uses partial revokes. A database-level revoke can restrict a global grant in this database."
                    : null);
            default:
                throw new InvalidOperationException("This change is unavailable for the selected account.");
        }
    }

    public async Task ExecuteSecurityStatementAsync(SecurityStatement statement, string? password, CancellationToken token)
    {
        if (statement.NeedsPassword && (string.IsNullOrEmpty(password) || password.Contains('\0')))
        {
            throw new InvalidOperationException("Enter a password.");
        }
        await using var connection = MySqlSession.CreateConnection(options, database: null, noBackslashEscapes: statement.NeedsPassword);
        await connection.OpenAsync(token).ConfigureAwait(false);
        if (statement.PartialRevokes is { } expected)
        {
            using var check = new MySqlCommand("SELECT @@GLOBAL.partial_revokes;", connection) { CommandTimeout = 10 };
            if (Convert.ToInt32(await check.ExecuteScalarAsync(token).ConfigureAwait(false)) != (expected ? 1 : 0))
            {
                throw new InvalidOperationException("The server's partial_revokes setting changed. Review the privilege statement again.");
            }
        }

        string sql = statement.Sql;
        if (statement.NeedsPassword)
        {
            using var mode = new MySqlCommand("SET SESSION sql_mode = 'NO_BACKSLASH_ESCAPES';", connection) { CommandTimeout = 10 };
            await mode.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            sql += "?password";
        }
        using var command = new MySqlCommand(sql + ";", connection) { CommandTimeout = 30 };
        if (statement.NeedsPassword)
        {
            command.Parameters.AddWithValue("password", password);
        }
        try
        {
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        catch (MySqlException) when (statement.NeedsPassword && token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (MySqlException exception) when (statement.NeedsPassword)
        {
            throw new InvalidOperationException(exception.Number switch
            {
                1819 => "MySQL rejected the password under its password policy.",
                1396 => "MySQL rejected the account change. Check whether the account already exists or was removed.",
                _ => $"The password change could not be confirmed. MySQL error {exception.Number}. Refresh the list before retrying."
            });
        }
    }

    private async Task<bool> ReadPartialRevokesAsync(CancellationToken token)
    {
        var values = await ReadMetadataAsync("SELECT @@GLOBAL.partial_revokes;", null, row => row.GetBoolean(0), token).ConfigureAwait(false);
        return values.Single();
    }

    private static (string Privilege, string Resource) MySqlPermissionTarget(SecurityPermissionTarget target, string permission,
        bool partialRevokes)
    {
        var item = target.Object;
        switch (target.Scope)
        {
            case SecurityPermissionScope.Server:
                return (permission, "*.*");
            case SecurityPermissionScope.Database when target.Database is { Length: > 0 } database:
                string literal = partialRevokes ? database : database.Replace("%", "\\%", StringComparison.Ordinal)
                    .Replace("_", "\\_", StringComparison.Ordinal);
                return (permission, $"{MySqlStatements.QuoteIdentifier(literal)}.*");
            case SecurityPermissionScope.Object when item is { Kind: DatabaseObjectKind.Table or DatabaseObjectKind.View }:
                return (permission, MySqlStatements.QualifiedName(item.Schema, item.Name));
            case SecurityPermissionScope.Column when item is { Kind: DatabaseObjectKind.Table or DatabaseObjectKind.View } &&
                                                     target.Column is { Length: > 0 } column:
                return ($"{permission} ({MySqlStatements.QuoteIdentifier(column)})", MySqlStatements.QualifiedName(item.Schema, item.Name));
            case SecurityPermissionScope.Procedure when item is { Kind: DatabaseObjectKind.Procedure }:
            case SecurityPermissionScope.Function when item is { Kind: DatabaseObjectKind.Function }:
                return (permission, $"{MySqlStatements.ObjectKeyword(item.Kind)} {MySqlStatements.QualifiedName(item.Schema, item.Name)}");
            default:
                throw new InvalidOperationException("Choose a valid MySQL privilege target.");
        }
    }

    private static bool IsAccessDenied(MySqlException exception) => exception.Number is 1044 or 1045 or 1142 or 1143 or 1227;

    private static string AccountName(SecurityPrincipal principal) =>
        principal is { Kind: SecurityPrincipalKind.Account, Host: { Length: > 0 } host } &&
        !principal.Name.Contains('\0') && !host.Contains('\0')
            ? AccountName(principal.Name, host) : throw new InvalidOperationException("Choose a MySQL account with a host.");

    private static string AccountName(string name, string host) =>
        $"{(name.Length == 0 ? "''" : MySqlStatements.QuoteIdentifier(name))}@{MySqlStatements.QuoteIdentifier(host)}";
}
