using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckMySqlSecurityAsync(MySqlCatalog catalog, MySqlConnectionOptions options, CancellationToken token)
    {
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string database = $"sw_access_{suffix}";
        string shadow = $"swXaccessX{suffix}";
        string password = $"Sw-1!'\\{Guid.NewGuid():N}";
        string nextPassword = $"Sw-2!'\\{Guid.NewGuid():N}";
        var account = new SecurityPrincipal($"sw'`_{suffix}", SecurityPrincipalKind.Account, "%");
        var role = new SecurityPrincipal($"sw_role_{suffix}", SecurityPrincipalKind.Account, "localhost");
        string accountSql = MySqlStatements.QuoteIdentifier(account.Name) + "@`%`";
        string roleSql = MySqlStatements.QuoteIdentifier(role.Name) + "@`localhost`";
        string table = MySqlStatements.QualifiedName(database, "data");
        string shadowTable = MySqlStatements.QualifiedName(shadow, "data");
        string quotedDatabase = MySqlStatements.QuoteIdentifier(database);
        string quotedShadow = MySqlStatements.QuoteIdentifier(shadow);
        await using var control = await MySqlSession.ConnectAsync(options, token);
        var (_, mode) = await ExecuteAsync(control, "SELECT @@GLOBAL.partial_revokes;", token);
        string original = mode.OfType<RowsReceived>().Single().Rows.Single()[0]!;
        try
        {
            await ExecuteAsync(control, $"""
                SET GLOBAL partial_revokes = 0;
                CREATE DATABASE {quotedDatabase};
                CREATE DATABASE {quotedShadow};
                CREATE TABLE {table} (id INT, private_value INT, INDEX ix_properties (id));
                CREATE TABLE {shadowTable} (id INT, private_value INT);
                INSERT INTO {table} VALUES (7, 42);
                INSERT INTO {shadowTable} VALUES (11, 42);
                """, token);
            var create = await catalog.BuildSecurityStatementAsync(new SecurityChange(SecurityAction.CreateAccount, account), token);
            Check(create.NeedsPassword && create.Preview.Contains("<password hidden>", StringComparison.Ordinal) &&
                !create.Preview.Contains(password, StringComparison.Ordinal), "MySQL security preview must redact the password.");
            await catalog.ExecuteSecurityStatementAsync(create, password, token);
            await Apply(new SecurityChange(SecurityAction.CreateRole, role));
            await Apply(new SecurityChange(SecurityAction.AddRole, account, role, WithOption: true));
            await Apply(new SecurityChange(SecurityAction.DefaultAllRoles, account));

            var principals = await catalog.ListSecurityPrincipalsAsync(token);
            account = principals.Items.Single(item => item.Name == account.Name);
            role = principals.Items.Single(item => item.Name == role.Name);
            var details = await catalog.ReadSecurityDetailsAsync(account, token);
            Check(account.Locked == false && role.Type == "Assigned role" &&
                details.Memberships.Any(item => item.Role == roleSql &&
                    item.Options?.Contains("Default · Admin option", StringComparison.Ordinal) == true),
                "MySQL must show the exact account, role membership, default role, and admin option.");
            Check((await catalog.ReadSecurityDetailsAsync(role, token)).Memberships.Any(item => item.Member == accountSql),
                "Inspecting a MySQL role must show its members.");

            var target = new SecurityPermissionTarget(SecurityPermissionScope.Database, database);
            var grant = new SecurityChange(SecurityAction.Grant, role, Target: target, Permission: "SELECT");
            var literalGrant = await catalog.BuildSecurityStatementAsync(grant, token);
            Check(literalGrant.Preview.Contains("sw\\_access\\_", StringComparison.Ordinal),
                "A database grant must escape MySQL wildcard characters when partial revokes are disabled.");
            await catalog.ExecuteSecurityStatementAsync(literalGrant, null, token);
            var limited = new MySqlConnectionOptions(options.Host, options.Port, account.Name, password)
            {
                CaCertificateFile = options.CaCertificateFile,
                TlsMode = options.TlsMode
            };
            await using (var user = await MySqlSession.ConnectAsync(limited, token))
            {
                await CheckScalarAsync(user, $"SELECT id FROM {table};", "7", token);
                await ExpectAsync<MySqlException>(() => ExecuteAsync(user, $"SELECT id FROM {shadowTable};", token));
            }
            var limitedCatalog = new MySqlCatalog(limited);
            var limitedProperties = await limitedCatalog.ReadObjectPropertiesAsync(
                new DatabaseObject(database, "data", DatabaseObjectKind.Table), token);
            Check(limitedProperties.Space.EstimatedRows is not null &&
                limitedProperties.Indexes is [{ Name: "ix_properties", SizeBytes: null }] &&
                limitedProperties.Note?.Contains("require access", StringComparison.Ordinal) == true,
                "MySQL properties must display shared metadata when the account cannot read per-index allocation.");
            var visible = await limitedCatalog.ListSecurityPrincipalsAsync(token);
            Check(visible.Items is [{ Host: null, Protected: true }] &&
                (await limitedCatalog.ReadSecurityDetailsAsync(visible.Items[0], token)).Grants.Count != 0,
                "A limited account must still be able to inspect its own grants.");
            Check((await catalog.ReadSecurityDetailsAsync(role, token)).Grants.Any(item => item.Permission.Contains("SELECT", StringComparison.Ordinal)),
                "The grant must be visible in the selected role's explicit SQL.");
            await Apply(grant with { Action = SecurityAction.Revoke });

            await ExecuteAsync(control, "SET GLOBAL partial_revokes = 1;", token);
            await ExpectAsync<InvalidOperationException>(() => catalog.ExecuteSecurityStatementAsync(literalGrant, null, token));
            var partialGrant = await catalog.BuildSecurityStatementAsync(grant, token);
            Check(partialGrant.Preview.Contains(quotedDatabase + ".*", StringComparison.Ordinal),
                "With partial revokes enabled, the server treats wildcard characters as literal.");
            await catalog.ExecuteSecurityStatementAsync(partialGrant, null, token);
            await using (var user = await MySqlSession.ConnectAsync(limited, token))
            {
                await CheckScalarAsync(user, $"SELECT id FROM {table};", "7", token);
                await ExpectAsync<MySqlException>(() => ExecuteAsync(user, $"SELECT id FROM {shadowTable};", token));
            }
            await Apply(grant with { Action = SecurityAction.Revoke });
            await Apply(new SecurityChange(SecurityAction.ClearDefaultRoles, account));
            await Apply(new SecurityChange(SecurityAction.RemoveRole, account, role));
            Check((await catalog.ReadSecurityDetailsAsync(account, token)).Memberships.Count == 0,
                "Removing a MySQL role must clear its membership.");

            var column = new SecurityPermissionTarget(SecurityPermissionScope.Column, database,
                Object: new DatabaseObject(database, "data", DatabaseObjectKind.Table), Column: "id");
            await Apply(new SecurityChange(SecurityAction.Grant, account, Target: column, Permission: "SELECT"));
            await Apply(new SecurityChange(SecurityAction.SetPassword, account), nextPassword);
            var reset = new MySqlConnectionOptions(options.Host, options.Port, account.Name, nextPassword)
            {
                CaCertificateFile = options.CaCertificateFile,
                TlsMode = options.TlsMode
            };
            await using (var user = await MySqlSession.ConnectAsync(reset, token))
            {
                await CheckScalarAsync(user, $"SELECT id FROM {table};", "7", token);
                await ExpectAsync<MySqlException>(() => ExecuteAsync(user, $"SELECT private_value FROM {table};", token));
            }
            await Apply(new SecurityChange(SecurityAction.Disable, account));
            Check((await catalog.ListSecurityPrincipalsAsync(token)).Items.Single(item => item.Name == account.Name).Locked == true,
                "MySQL account lock must be reflected in the catalog.");
            await Apply(new SecurityChange(SecurityAction.Enable, account));
            await Apply(new SecurityChange(SecurityAction.DropPrincipal, account));
            await Apply(new SecurityChange(SecurityAction.DropPrincipal, role));
            Console.WriteLine("PASS MySQL accounts, roles, password changes, database wildcard isolation, and column privileges");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ExecuteAsync(control, $"""
                DROP USER IF EXISTS {accountSql}, {roleSql};
                DROP DATABASE IF EXISTS {quotedDatabase};
                DROP DATABASE IF EXISTS {quotedShadow};
                SET GLOBAL partial_revokes = {original};
                """, cleanup.Token);
        }

        async Task Apply(SecurityChange change, string? secret = null)
        {
            var statement = await catalog.BuildSecurityStatementAsync(change, token);
            await catalog.ExecuteSecurityStatementAsync(statement, secret, token);
        }
    }

    private static async Task CheckSqlServerSecurityAsync(SqlServerCatalog catalog, SqlServerSession session, string database,
        DatabaseObject table, CancellationToken token)
    {
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string password = $"Sw-1!'\\{Guid.NewGuid():N}";
        string nextPassword = $"Sw-2!'\\{Guid.NewGuid():N}";
        var login = new SecurityPrincipal($"SwLogin]{suffix}", SecurityPrincipalKind.SqlLogin);
        var serverRole = new SecurityPrincipal($"SwServerRole{suffix}", SecurityPrincipalKind.ServerRole);
        var user = new SecurityPrincipal("Sales]Reader", SecurityPrincipalKind.DatabaseUser);
        var dbRole = new SecurityPrincipal("Sales Test Role", SecurityPrincipalKind.DatabaseRole);
        string loginName = SqlServerLanguage.QuoteIdentifier(login.Name);
        string serverRoleName = SqlServerLanguage.QuoteIdentifier(serverRole.Name);
        try
        {
            var create = await catalog.BuildSecurityStatementAsync(null, new SecurityChange(SecurityAction.CreateSqlLogin, login), token);
            Check(create.NeedsPassword && create.Preview.Contains(loginName, StringComparison.Ordinal) &&
                create.Preview.Contains("<password hidden>", StringComparison.Ordinal), "SQL login preview must quote the name and redact the password.");
            await catalog.ExecuteSecurityStatementAsync(null, create, password, token);
            await Apply(null, new SecurityChange(SecurityAction.CreateRole, serverRole));
            var serverPrincipals = (await catalog.ListSecurityPrincipalsAsync(null, token)).Items;
            login = serverPrincipals.Single(item => item.Name == login.Name);
            serverRole = serverPrincipals.Single(item => item.Name == serverRole.Name);
            await Apply(null, new SecurityChange(SecurityAction.AddRole, login, serverRole));
            await Apply(null, new SecurityChange(SecurityAction.Grant, serverRole,
                Target: new SecurityPermissionTarget(SecurityPermissionScope.Server), Permission: "VIEW SERVER STATE"));
            var serverDetails = await catalog.ReadSecurityDetailsAsync(null, serverRole, token);
            Check(serverDetails.Memberships.Any(item => item.Member == login.Name) &&
                serverDetails.Grants.Any(item => item.Permission == "VIEW SERVER STATE" && item.Target == "Server"),
                "SQL Server must report the explicit server grant and members of a server role.");
            await Apply(null, new SecurityChange(SecurityAction.Disable, login));
            Check((await catalog.ListSecurityPrincipalsAsync(null, token)).Items.Single(item => item.Name == login.Name).Locked == true,
                "A disabled SQL login must be marked disabled.");
            await Apply(null, new SecurityChange(SecurityAction.Enable, login));
            await Apply(null, new SecurityChange(SecurityAction.SetPassword, login), nextPassword);
            string passwordLiteral = "N'" + nextPassword.Replace("'", "''", StringComparison.Ordinal) + "'";
            string loginLiteral = "N'" + login.Name.Replace("'", "''", StringComparison.Ordinal) + "'";
            await CheckScalarAsync(session,
                $"SELECT PWDCOMPARE({passwordLiteral}, CONVERT(varbinary(256), LOGINPROPERTY({loginLiteral}, 'PasswordHash')));", "1", token);

            await Apply(database, new SecurityChange(SecurityAction.CreateDatabaseUser, user, login));
            await Apply(database, new SecurityChange(SecurityAction.CreateRole, dbRole));
            var databasePrincipals = (await catalog.ListSecurityPrincipalsAsync(database, token)).Items;
            user = databasePrincipals.Single(item => item.Name == user.Name);
            dbRole = databasePrincipals.Single(item => item.Name == dbRole.Name);
            await Apply(database, new SecurityChange(SecurityAction.AddRole, user, dbRole));
            var objectTarget = new SecurityPermissionTarget(SecurityPermissionScope.Object, database, Object: table);
            await Apply(database, new SecurityChange(SecurityAction.Grant, dbRole, Target: objectTarget, Permission: "SELECT", WithOption: true));
            var columnTarget = objectTarget with { Scope = SecurityPermissionScope.Column, Column = "id" };
            await Apply(database, new SecurityChange(SecurityAction.Deny, user, Target: columnTarget, Permission: "SELECT"));
            var roleDetails = await catalog.ReadSecurityDetailsAsync(database, dbRole, token);
            var userDetails = await catalog.ReadSecurityDetailsAsync(database, user, token);
            Check(user.Details?.Contains(login.Name, StringComparison.Ordinal) == true &&
                roleDetails.Grants.Any(item => item.State == "GRANT WITH GRANT OPTION" && item.Target?.Contains("Order]]Items") == true) &&
                userDetails.Grants.Any(item => item.State == "DENY" && item.Target?.EndsWith("([id])", StringComparison.Ordinal) == true) &&
                userDetails.Memberships.Any(item => item.Role == dbRole.Name),
                "SQL Server must distinguish login mappings, roles, grants with grant option, and column denies.");
            await Apply(database, new SecurityChange(SecurityAction.Revoke, user, Target: columnTarget, Permission: "SELECT"));
            Check((await catalog.ReadSecurityDetailsAsync(database, user, token)).Grants.All(item => item.State != "DENY"),
                "A column revoke must remove the explicit deny.");
            var staleDrop = await catalog.BuildSecurityStatementAsync(database,
                new SecurityChange(SecurityAction.DropPrincipal, dbRole with { Identity = "FF" }), token);
            await ExpectAsync<SqlException>(() => catalog.ExecuteSecurityStatementAsync(database, staleDrop, null, token));
            await Apply(database, new SecurityChange(SecurityAction.RemoveRole, user, dbRole));
            await Apply(database, new SecurityChange(SecurityAction.DropPrincipal, user));
            await Apply(database, new SecurityChange(SecurityAction.DropPrincipal, dbRole));
            await Apply(null, new SecurityChange(SecurityAction.RemoveRole, login, serverRole));
            await Apply(null, new SecurityChange(SecurityAction.DropPrincipal, login));
            await Apply(null, new SecurityChange(SecurityAction.DropPrincipal, serverRole));
            Console.WriteLine("PASS SQL Server logins, database users, roles, passwords, grants, denies, and stale identity checks");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ExecuteAsync(session, $"""
                IF USER_ID(N'Sales]Reader') IS NOT NULL DROP USER [Sales]]Reader];
                IF USER_ID(N'Sales Test Role') IS NOT NULL DROP ROLE [Sales Test Role];
                USE master;
                IF SUSER_ID(N'{login.Name}') IS NOT NULL DROP LOGIN {loginName};
                IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'{serverRole.Name}' AND type = 'R')
                    DROP SERVER ROLE {serverRoleName};
                """, cleanup.Token);
            await session.ChangeDatabaseAsync(database, cleanup.Token);
        }

        async Task Apply(string? scope, SecurityChange change, string? secret = null)
        {
            var statement = await catalog.BuildSecurityStatementAsync(scope, change, token);
            await catalog.ExecuteSecurityStatementAsync(scope, statement, secret, token);
        }
    }
}

internal static partial class WindowChecks
{
    private static async Task CheckSecurityExplorerAsync(MainWindow window, QueryPane original, bool mySql)
    {
        var tree = Find<TreeView>(window, "ObjectTree");
        var server = GetChildContainer(window, tree, 0);
        var row = GetNodeRow(window, server);
        var menu = row.ContextMenu!;
        int menuIndex = menu.Items.IndexOf(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "_Users and Permissions…")));
        var tabs = Find<TabControl>(window, "QueryTabs");
        var originalTab = (TabItem)tabs.SelectedItem;
        int queryTabs = tabs.Items.OfType<TabItem>().Count(item => item.Content is QueryPane);
        await ClickContextActionAsync(window, row, menu, menuIndex);
        await WaitUntilAsync(() => (tabs.SelectedItem as TabItem)?.Content is SecurityPane, "The security tool did not open.");
        var tab = (TabItem)tabs.SelectedItem;
        var pane = (SecurityPane)tab.Content;
        try
        {
            await WaitUntilAsync(() => pane.PrincipalsGrid.Items.Count > 0 && pane.PrincipalsGrid.IsEnabled, "Security principals did not load.");
            var selected = pane.PrincipalsGrid.Items.OfType<SecurityPrincipal>().First();
            pane.PrincipalsGrid.SelectedItem = selected;
            await WaitUntilAsync(() => pane.PrincipalsGrid.IsEnabled && pane.SelectionName.Text == selected.DisplayName &&
                pane.DetailNote.Text.Length > 0,
                "The selected principal's details did not load.");
            if (!mySql)
            {
                await pane.SelectDatabaseAsync("tempdb");
                Program.Check(pane.Database == "tempdb" && pane.PrincipalsGrid.Items.OfType<SecurityPrincipal>()
                    .Any(item => item.Kind == SecurityPrincipalKind.DatabaseRole), "Selecting a SQL Server database must load its own roles.");
            }

            string name = "sw_ui_" + Guid.NewGuid().ToString("N")[..8];
            string password = "Sw-1!'\\" + Guid.NewGuid().ToString("N");
            string statement = $"DROP USER IF EXISTS `{name}`@`localhost`;";
            var interaction = window.Dispatcher.InvokeAsync(async () =>
            {
                await WaitUntilAsync(() => Application.Current.Windows.OfType<SecurityChangeDialog>().Any(item => item.IsVisible),
                    "The security change dialog did not open.");
                var dialog = Application.Current.Windows.OfType<SecurityChangeDialog>().Single(item => item.IsVisible);
                try
                {
                    if (mySql)
                    {
                        dialog.NameInput.Text = name;
                        dialog.PasswordInput.Password = password;
                        Click(dialog.ReviewButton);
                        await WaitUntilAsync(() => dialog.ApplyButton.IsVisible, "The security preview did not open.");
                        Program.Check(dialog.SqlPreview.IsReadOnly && dialog.SqlPreview.Text.Contains(name, StringComparison.Ordinal) &&
                            dialog.SqlPreview.Text.Contains("<password hidden>", StringComparison.Ordinal) &&
                            !dialog.SqlPreview.Text.Contains(password, StringComparison.Ordinal) && !dialog.ApplyButton.IsDefault,
                            "Security Apply must require explicit confirmation and hide the password.");
                        Click(dialog.ApplyButton);
                    }
                    else
                    {
                        Program.Check(dialog.RelatedRow.IsVisible && dialog.RelatedPicker.Items.Count != 0 &&
                            dialog.ContextText.Text.Contains("tempdb", StringComparison.Ordinal),
                            "The SQL Server database user form must show the database and available logins.");
                    }
                }
                finally
                {
                    if (dialog.IsVisible)
                    {
                        dialog.Close();
                    }
                }
            }, DispatcherPriority.Background);
            Click(pane.NewButton);
            await await interaction;
            if (mySql)
            {
                try
                {
                    await WaitUntilAsync(() => pane.PrincipalsGrid.Items.OfType<SecurityPrincipal>().Any(item => item.Name == name),
                        "Creating a MySQL user from the tool must refresh the visible accounts.");
                    Program.Check(tabs.Items.OfType<TabItem>().Count(item => item.Content is QueryPane) == queryTabs,
                        "Security changes must stay outside the query workspace.");
                    await CheckPermissionPreviewAsync(window, pane, name, original.Server!.Preferences.Database, mySql: true);
                }
                finally
                {
                    tabs.SelectedItem = originalTab;
                    await ExecuteAsync(window, original, statement);
                }
            }
            else
            {
                await CheckPermissionPreviewAsync(window, pane, "guest", "tempdb", mySql: false);
            }
        }
        finally
        {
            MainWindow.CloseQueryCommand.Execute(tab, window);
            await WaitUntilAsync(() => !tabs.Items.Contains(tab), "The security workspace tab did not close.");
            tabs.SelectedItem = originalTab;
        }
        Console.WriteLine($"PASS {(mySql ? "MySQL" : "SQL Server")} Users and Permissions workspace");
    }

    private static async Task CheckPermissionPreviewAsync(MainWindow window, SecurityPane pane, string name, string database, bool mySql)
    {
        pane.PrincipalsGrid.SelectedItem = pane.PrincipalsGrid.Items.OfType<SecurityPrincipal>().Single(item => item.Name == name);
        await WaitUntilAsync(() => pane.PermissionsButton.IsEnabled, "The selected principal's permission editor did not become available.");
        var interaction = window.Dispatcher.InvokeAsync(async () =>
        {
            var dialog = Application.Current.Windows.OfType<SecurityChangeDialog>().Single(item => item.IsVisible);
            try
            {
                await WaitUntilAsync(() => dialog.ReviewButton.IsEnabled && dialog.PermissionPicker.Items.Count != 0,
                    "The database permission choices did not load.");
                if (mySql)
                {
                    dialog.DatabasePicker.SelectedItem = database;
                    await WaitUntilAsync(() => dialog.ReviewButton.IsEnabled && dialog.PermissionPicker.Items.Count != 0,
                        "Changing the MySQL database did not load its privilege choices.");
                }
                string permission = mySql ? "SELECT" : "CONNECT";
                dialog.PermissionPicker.SelectedItem = permission;
                Click(dialog.ReviewButton);
                await WaitUntilAsync(() => dialog.ApplyButton.IsVisible, "A database permission should generate a preview.");
                Program.Check(dialog.SqlPreview.Text.StartsWith($"GRANT {permission} ", StringComparison.Ordinal) &&
                    dialog.SqlPreview.Text.Contains(name, StringComparison.Ordinal),
                    "The permission editor must preview the selected privilege and principal.");
            }
            finally
            {
                dialog.Close();
            }
        }, DispatcherPriority.Background);
        Click(pane.PermissionsButton);
        await await interaction;
    }
}
