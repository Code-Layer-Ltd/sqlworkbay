using System.Text;
using MySqlConnector;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed partial class MySqlCatalog
{
    public async Task<SecurityPrincipals> ListSecurityPrincipalsAsync(CancellationToken Token)
    {
        IReadOnlyList<SecurityPrincipal> Accounts;
        try
        {
            Accounts = await ReadMetadataAsync("""
                SELECT User, Host, plugin, account_locked,
                    CAST(CURRENT_USER() AS BINARY) = CAST(CONCAT(User, '@', Host) AS BINARY)
                FROM mysql.user ORDER BY User, Host;
                """, null, Row =>
            {
                string User = Row.GetString(0);
                string Host = Row.GetString(1);
                bool System = Host == "localhost" && User is "mysql.infoschema" or "mysql.session" or "mysql.sys";
                return new SecurityPrincipal(User, SecurityPrincipalKind.Account, Host, "Account", Row.GetString(2),
                    Row.GetString(3) == "Y", System || Row.GetBoolean(4));
            }, Token).ConfigureAwait(false);
        }
        catch (MySqlException Exception) when (IsAccessDenied(Exception))
        {
            var Current = await ReadMetadataAsync("SELECT CURRENT_USER();", null,
                Row => new SecurityPrincipal(Row.GetString(0), SecurityPrincipalKind.Account, Type: "Connected account", Protected: true),
                Token).ConfigureAwait(false);
            return new SecurityPrincipals(Current, "Only the connected account is visible. Listing other accounts requires access to mysql.user.");
        }

        const string Note = "MySQL stores users and roles as accounts. Accounts currently granted as roles are marked Assigned role.";
        try
        {
            var Assignments = await ReadMetadataAsync("SELECT DISTINCT FROM_USER, FROM_HOST FROM mysql.role_edges;", null,
                Row => (Name: Row.GetString(0), Host: Row.GetString(1)), Token).ConfigureAwait(false);
            var Roles = Assignments.ToHashSet();
            return new SecurityPrincipals(Accounts.Select(Account => Roles.Contains((Account.Name, Account.Host!))
                ? Account with { Type = "Assigned role" } : Account).ToArray(), Note);
        }
        catch (MySqlException Exception) when (IsAccessDenied(Exception))
        {
            return new SecurityPrincipals(Accounts, "Role assignments require visibility of mysql.role_edges.");
        }
    }

    public async Task<SecurityDetails> ReadSecurityDetailsAsync(SecurityPrincipal Principal, CancellationToken Token)
    {
        const string Direct = "Shows explicit grant statements. Active or mandatory roles may add effective access.";
        if (Principal.Host is null)
        {
            var Own = await ReadMetadataAsync("SHOW GRANTS;", null, Row => new SecurityGrant(Row.GetString(0)), Token).ConfigureAwait(false);
            return new SecurityDetails([], Own, $"The role catalog is unavailable. {Direct}");
        }

        IReadOnlyList<SecurityGrant> Grants = [];
        IReadOnlyList<SecurityMembership> Memberships = [];
        string Note = Direct;
        try
        {
            Grants = await ReadMetadataAsync($"SHOW GRANTS FOR {AccountName(Principal)};", null,
                Row => new SecurityGrant(Row.GetString(0)), Token).ConfigureAwait(false);
        }
        catch (MySqlException Exception) when (IsAccessDenied(Exception))
        {
            Note += " The server withheld grant statements for this account.";
        }

        try
        {
            Memberships = await ReadMetadataAsync("""
                SELECT e.FROM_USER, e.FROM_HOST, e.TO_USER, e.TO_HOST,
                    e.WITH_ADMIN_OPTION, d.DEFAULT_ROLE_USER IS NOT NULL
                FROM mysql.role_edges AS e
                LEFT JOIN mysql.default_roles AS d ON d.DEFAULT_ROLE_USER = e.FROM_USER AND d.DEFAULT_ROLE_HOST = e.FROM_HOST
                    AND d.USER = e.TO_USER AND d.HOST = e.TO_HOST
                WHERE (CAST(e.TO_USER AS BINARY) = UNHEX(?user) AND CAST(e.TO_HOST AS BINARY) = UNHEX(?host))
                    OR (CAST(e.FROM_USER AS BINARY) = UNHEX(?user) AND CAST(e.FROM_HOST AS BINARY) = UNHEX(?host))
                ORDER BY e.FROM_USER, e.FROM_HOST, e.TO_USER, e.TO_HOST;
                """, Command =>
            {
                Command.Parameters.AddWithValue("user", Convert.ToHexString(Encoding.UTF8.GetBytes(Principal.Name)));
                Command.Parameters.AddWithValue("host", Convert.ToHexString(Encoding.UTF8.GetBytes(Principal.Host)));
            }, Row =>
            {
                string Role = AccountName(Row.GetString(0), Row.GetString(1));
                string Member = AccountName(Row.GetString(2), Row.GetString(3));
                string? Membership = (Row.GetBoolean(5), Row.GetString(4) == "Y") switch
                {
                    (true, true) => "Default · Admin option",
                    (true, false) => "Default",
                    (false, true) => "Admin option",
                    _ => null
                };
                return new SecurityMembership(Role, Member, Membership);
            }, Token).ConfigureAwait(false);
        }
        catch (MySqlException Exception) when (IsAccessDenied(Exception))
        {
            Note += " Role memberships require visibility of mysql.role_edges and mysql.default_roles.";
        }
        return new SecurityDetails(Memberships, Grants, Note);
    }

    public async Task<IReadOnlyList<string>> ListPermissionChoicesAsync(SecurityPermissionScope Scope, CancellationToken Token)
    {
        if (Scope != SecurityPermissionScope.Server)
        {
            return Scope switch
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
        var Choices = await ReadMetadataAsync("SHOW PRIVILEGES;", null, Row => Row.GetString(0).ToUpperInvariant(), Token)
            .ConfigureAwait(false);
        return Choices.Where(Choice => Choice is not ("GRANT OPTION" or "PROXY" or "USAGE") &&
            Choice.All(Character => char.IsAsciiLetterUpper(Character) || char.IsAsciiDigit(Character) || Character is ' ' or '_'))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    public async Task<SecurityStatement> BuildSecurityStatementAsync(SecurityChange Change, CancellationToken Token)
    {
        var Principal = Change.Principal;
        string Account = AccountName(Principal);
        if (Change.Action is SecurityAction.CreateAccount or SecurityAction.CreateRole &&
            (string.IsNullOrWhiteSpace(Principal.Name) || Principal.Name.Length > 32 || Principal.Host!.Length > 255))
        {
            throw new InvalidOperationException("Enter a user or role name of 1–32 characters and a host of up to 255 characters.");
        }

        switch (Change.Action)
        {
            case SecurityAction.CreateAccount:
                return new SecurityStatement($"CREATE USER {Account} IDENTIFIED BY ", NeedsPassword: true);
            case SecurityAction.CreateRole:
                return new SecurityStatement($"CREATE ROLE {Account}");
            case SecurityAction.DropPrincipal when !Principal.Protected:
                return new SecurityStatement($"DROP USER {Account}");
            case SecurityAction.Disable when !Principal.Protected:
                return new SecurityStatement($"ALTER USER {Account} ACCOUNT LOCK");
            case SecurityAction.Enable when !Principal.Protected:
                return new SecurityStatement($"ALTER USER {Account} ACCOUNT UNLOCK");
            case SecurityAction.SetPassword when !Principal.Protected && Principal.Details is
                "caching_sha2_password" or "mysql_native_password" or "sha256_password":
                return new SecurityStatement($"SET PASSWORD FOR {Account} = ", NeedsPassword: true);
            case SecurityAction.AddRole or SecurityAction.RemoveRole when Change.Related is { } Role:
                string RoleName = AccountName(Role);
                if (RoleName == Account)
                {
                    throw new InvalidOperationException("Choose a different account as the role.");
                }
                return Change.Action == SecurityAction.AddRole
                    ? new SecurityStatement($"GRANT {RoleName} TO {Account}{(Change.WithOption ? " WITH ADMIN OPTION" : "")}")
                    : new SecurityStatement($"REVOKE {RoleName} FROM {Account}");
            case SecurityAction.DefaultAllRoles:
                return new SecurityStatement($"SET DEFAULT ROLE ALL TO {Account}");
            case SecurityAction.ClearDefaultRoles:
                return new SecurityStatement($"SET DEFAULT ROLE NONE TO {Account}");
            case SecurityAction.Grant or SecurityAction.Revoke when Change.Target is { } Target:
                var Choices = await ListPermissionChoicesAsync(Target.Scope, Token).ConfigureAwait(false);
                if (Change.Permission is not { } Permission || !Choices.Contains(Permission, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException("Choose a privilege supported for this target.");
                }
                bool? PartialRevokes = Target.Scope == SecurityPermissionScope.Database
                    ? await ReadPartialRevokesAsync(Token).ConfigureAwait(false) : null;
                var (Privilege, Resource) = MySqlPermissionTarget(Target, Permission, PartialRevokes == true);
                bool Grant = Change.Action == SecurityAction.Grant;
                string Sql = Grant
                    ? $"GRANT {Privilege} ON {Resource} TO {Account}{(Change.WithOption ? " WITH GRANT OPTION" : "")}"
                    : $"REVOKE {Privilege} ON {Resource} FROM {Account}";
                return new SecurityStatement(Sql, PartialRevokes: PartialRevokes, Note: !Grant && PartialRevokes == true
                    ? "This server uses partial revokes. A database-level revoke can restrict a global grant in this database."
                    : null);
            default:
                throw new InvalidOperationException("This change is unavailable for the selected account.");
        }
    }

    public async Task ExecuteSecurityStatementAsync(SecurityStatement Statement, string? Password, CancellationToken Token)
    {
        if (Statement.NeedsPassword && (string.IsNullOrEmpty(Password) || Password.Contains('\0')))
        {
            throw new InvalidOperationException("Enter a password.");
        }
        await using var Connection = MySqlSession.CreateConnection(Options, TargetDatabase: null, NoBackslashEscapesArgument: Statement.NeedsPassword);
        await Connection.OpenAsync(Token).ConfigureAwait(false);
        if (Statement.PartialRevokes is { } Expected)
        {
            await using var Check = new MySqlCommand("SELECT @@GLOBAL.partial_revokes;", Connection) { CommandTimeout = 10 };
            if (Convert.ToInt32(await Check.ExecuteScalarAsync(Token).ConfigureAwait(false)) != (Expected ? 1 : 0))
            {
                throw new InvalidOperationException("The server's partial_revokes setting changed. Review the privilege statement again.");
            }
        }

        string Sql = Statement.Sql;
        if (Statement.NeedsPassword)
        {
            await using var Mode = new MySqlCommand("SET SESSION sql_mode = 'NO_BACKSLASH_ESCAPES';", Connection) { CommandTimeout = 10 };
            await Mode.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
            Sql += "?password";
        }
        await using var Command = new MySqlCommand(Sql + ";", Connection) { CommandTimeout = 30 };
        if (Statement.NeedsPassword)
        {
            Command.Parameters.AddWithValue("password", Password);
        }
        try
        {
            await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
        }
        catch (MySqlException) when (Statement.NeedsPassword && Token.IsCancellationRequested)
        {
            throw new OperationCanceledException(Token);
        }
        catch (MySqlException Exception) when (Statement.NeedsPassword)
        {
            throw new InvalidOperationException(Exception.Number switch
            {
                1819 => "MySQL rejected the password under its password policy.",
                1396 => "MySQL rejected the account change. Check whether the account already exists or was removed.",
                _ => $"The password change could not be confirmed. MySQL error {Exception.Number}. Refresh the list before retrying."
            });
        }
    }

    private async Task<bool> ReadPartialRevokesAsync(CancellationToken Token)
    {
        var Values = await ReadMetadataAsync("SELECT @@GLOBAL.partial_revokes;", null, Row => Row.GetBoolean(0), Token).ConfigureAwait(false);
        return Values.Single();
    }

    private static (string Privilege, string Resource) MySqlPermissionTarget(SecurityPermissionTarget Target, string Permission,
        bool PartialRevokes)
    {
        var Item = Target.Object;
        switch (Target.Scope)
        {
            case SecurityPermissionScope.Server:
                return (Permission, "*.*");
            case SecurityPermissionScope.Database when Target.Database is { Length: > 0 } Database:
                string Literal = PartialRevokes ? Database : Database.Replace("%", "\\%", StringComparison.Ordinal)
                    .Replace("_", "\\_", StringComparison.Ordinal);
                return (Permission, $"{MySqlStatements.QuoteIdentifier(Literal)}.*");
            case SecurityPermissionScope.Object when Item is { Kind: DatabaseObjectKind.Table or DatabaseObjectKind.View }:
                return (Permission, MySqlStatements.QualifiedName(Item.Schema, Item.Name));
            case SecurityPermissionScope.Column when Item is { Kind: DatabaseObjectKind.Table or DatabaseObjectKind.View } &&
                                                     Target.Column is { Length: > 0 } Column:
                return ($"{Permission} ({MySqlStatements.QuoteIdentifier(Column)})", MySqlStatements.QualifiedName(Item.Schema, Item.Name));
            case SecurityPermissionScope.Procedure when Item is { Kind: DatabaseObjectKind.Procedure }:
            case SecurityPermissionScope.Function when Item is { Kind: DatabaseObjectKind.Function }:
                return (Permission, $"{MySqlStatements.ObjectKeyword(Item.Kind)} {MySqlStatements.QualifiedName(Item.Schema, Item.Name)}");
            default:
                throw new InvalidOperationException("Choose a valid MySQL privilege target.");
        }
    }

    private static bool IsAccessDenied(MySqlException Exception) => Exception.Number is 1044 or 1045 or 1142 or 1143 or 1227;

    private static string AccountName(SecurityPrincipal Principal) =>
        Principal is { Kind: SecurityPrincipalKind.Account, Host: { Length: > 0 } Host } &&
        !Principal.Name.Contains('\0') && !Host.Contains('\0')
            ? AccountName(Principal.Name, Host) : throw new InvalidOperationException("Choose a MySQL account with a host.");

    private static string AccountName(string Name, string Host) =>
        $"{(Name.Length == 0 ? "''" : MySqlStatements.QuoteIdentifier(Name))}@{MySqlStatements.QuoteIdentifier(Host)}";
}
