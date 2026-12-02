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
    private static async Task CheckMySqlSecurityAsync(MySqlCatalog Catalog, MySqlConnectionOptions Options, CancellationToken Token)
    {
        string Suffix = Guid.NewGuid().ToString("N")[..8];
        string Database = $"sw_access_{Suffix}";
        string Shadow = $"swXaccessX{Suffix}";
        string Password = $"Sw-1!'\\{Guid.NewGuid():N}";
        string NextPassword = $"Sw-2!'\\{Guid.NewGuid():N}";
        var Account = new SecurityPrincipal($"sw'`_{Suffix}", SecurityPrincipalKind.Account, "%");
        var Role = new SecurityPrincipal($"sw_role_{Suffix}", SecurityPrincipalKind.Account, "localhost");
        string AccountSql = MySqlStatements.QuoteIdentifier(Account.Name) + "@`%`";
        string RoleSql = MySqlStatements.QuoteIdentifier(Role.Name) + "@`localhost`";
        string Table = MySqlStatements.QualifiedName(Database, "data");
        string ShadowTable = MySqlStatements.QualifiedName(Shadow, "data");
        string QuotedDatabase = MySqlStatements.QuoteIdentifier(Database);
        string QuotedShadow = MySqlStatements.QuoteIdentifier(Shadow);
        await using var Control = await MySqlSession.ConnectAsync(Options, Token);
        var (_, Mode) = await ExecuteAsync(Control, "SELECT @@GLOBAL.partial_revokes;", Token);
        string Original = Mode.OfType<RowsReceived>().Single().Rows.Single()[0]!;
        try
        {
            await ExecuteAsync(Control, $"""
                SET GLOBAL partial_revokes = 0;
                CREATE DATABASE {QuotedDatabase};
                CREATE DATABASE {QuotedShadow};
                CREATE TABLE {Table} (id INT, private_value INT, INDEX ix_properties (id));
                CREATE TABLE {ShadowTable} (id INT, private_value INT);
                INSERT INTO {Table} VALUES (7, 42);
                INSERT INTO {ShadowTable} VALUES (11, 42);
                """, Token);
            var Create = await Catalog.BuildSecurityStatementAsync(new SecurityChange(SecurityAction.CreateAccount, Account), Token);
            Check(Create.NeedsPassword && Create.Preview.Contains("<password hidden>", StringComparison.Ordinal) &&
                !Create.Preview.Contains(Password, StringComparison.Ordinal), "MySQL security preview must redact the password.");
            await Catalog.ExecuteSecurityStatementAsync(Create, Password, Token);
            await Apply(new SecurityChange(SecurityAction.CreateRole, Role));
            await Apply(new SecurityChange(SecurityAction.AddRole, Account, Role, WithOption: true));
            await Apply(new SecurityChange(SecurityAction.DefaultAllRoles, Account));

            var Principals = await Catalog.ListSecurityPrincipalsAsync(Token);
            Account = Principals.Items.Single(Item => Item.Name == Account.Name);
            Role = Principals.Items.Single(Item => Item.Name == Role.Name);
            var Details = await Catalog.ReadSecurityDetailsAsync(Account, Token);
            Check(Account.Locked == false && Role.Type == "Assigned role" &&
                Details.Memberships.Any(Item => Item.Role == RoleSql &&
                    Item.Options?.Contains("Default · Admin option", StringComparison.Ordinal) == true),
                "MySQL must show the exact account, role membership, default role, and admin option.");
            Check((await Catalog.ReadSecurityDetailsAsync(Role, Token)).Memberships.Any(Item => Item.Member == AccountSql),
                "Inspecting a MySQL role must show its members.");

            var Target = new SecurityPermissionTarget(SecurityPermissionScope.Database, Database);
            var Grant = new SecurityChange(SecurityAction.Grant, Role, Target: Target, Permission: "SELECT");
            var LiteralGrant = await Catalog.BuildSecurityStatementAsync(Grant, Token);
            Check(LiteralGrant.Preview.Contains("sw\\_access\\_", StringComparison.Ordinal),
                "A database grant must escape MySQL wildcard characters when partial revokes are disabled.");
            await Catalog.ExecuteSecurityStatementAsync(LiteralGrant, null, Token);
            var Limited = new MySqlConnectionOptions(Options.Host, Options.Port, Account.Name, Password)
            {
                CaCertificateFile = Options.CaCertificateFile,
                TlsMode = Options.TlsMode
            };
            await using (var User = await MySqlSession.ConnectAsync(Limited, Token))
            {
                await CheckScalarAsync(User, $"SELECT id FROM {Table};", "7", Token);
                await ExpectAsync<MySqlException>(() => ExecuteAsync(User, $"SELECT id FROM {ShadowTable};", Token));
            }
            var LimitedCatalog = new MySqlCatalog(Limited);
            var LimitedProperties = await LimitedCatalog.ReadObjectPropertiesAsync(
                new DatabaseObject(Database, "data", DatabaseObjectKind.Table), Token);
            Check(LimitedProperties.Space.EstimatedRows is not null &&
                LimitedProperties.Indexes is [{ Name: "ix_properties", SizeBytes: null }] &&
                LimitedProperties.Note?.Contains("require access", StringComparison.Ordinal) == true,
                "MySQL properties must display shared metadata when the account cannot read per-index allocation.");
            var Visible = await LimitedCatalog.ListSecurityPrincipalsAsync(Token);
            Check(Visible.Items is [{ Host: null, Protected: true }] &&
                (await LimitedCatalog.ReadSecurityDetailsAsync(Visible.Items[0], Token)).Grants.Count != 0,
                "A limited account must still be able to inspect its own grants.");
            Check((await Catalog.ReadSecurityDetailsAsync(Role, Token)).Grants.Any(Item => Item.Permission.Contains("SELECT", StringComparison.Ordinal)),
                "The grant must be visible in the selected role's explicit SQL.");
            await Apply(Grant with { Action = SecurityAction.Revoke });

            await ExecuteAsync(Control, "SET GLOBAL partial_revokes = 1;", Token);
            await ExpectAsync<InvalidOperationException>(() => Catalog.ExecuteSecurityStatementAsync(LiteralGrant, null, Token));
            var PartialGrant = await Catalog.BuildSecurityStatementAsync(Grant, Token);
            Check(PartialGrant.Preview.Contains(QuotedDatabase + ".*", StringComparison.Ordinal),
                "With partial revokes enabled, the server treats wildcard characters as literal.");
            await Catalog.ExecuteSecurityStatementAsync(PartialGrant, null, Token);
            await using (var User = await MySqlSession.ConnectAsync(Limited, Token))
            {
                await CheckScalarAsync(User, $"SELECT id FROM {Table};", "7", Token);
                await ExpectAsync<MySqlException>(() => ExecuteAsync(User, $"SELECT id FROM {ShadowTable};", Token));
            }
            await Apply(Grant with { Action = SecurityAction.Revoke });
            await Apply(new SecurityChange(SecurityAction.ClearDefaultRoles, Account));
            await Apply(new SecurityChange(SecurityAction.RemoveRole, Account, Role));
            Check((await Catalog.ReadSecurityDetailsAsync(Account, Token)).Memberships.Count == 0,
                "Removing a MySQL role must clear its membership.");

            var Column = new SecurityPermissionTarget(SecurityPermissionScope.Column, Database,
                Object: new DatabaseObject(Database, "data", DatabaseObjectKind.Table), Column: "id");
            await Apply(new SecurityChange(SecurityAction.Grant, Account, Target: Column, Permission: "SELECT"));
            await Apply(new SecurityChange(SecurityAction.SetPassword, Account), NextPassword);
            var Reset = new MySqlConnectionOptions(Options.Host, Options.Port, Account.Name, NextPassword)
            {
                CaCertificateFile = Options.CaCertificateFile,
                TlsMode = Options.TlsMode
            };
            await using (var User = await MySqlSession.ConnectAsync(Reset, Token))
            {
                await CheckScalarAsync(User, $"SELECT id FROM {Table};", "7", Token);
                await ExpectAsync<MySqlException>(() => ExecuteAsync(User, $"SELECT private_value FROM {Table};", Token));
            }
            await Apply(new SecurityChange(SecurityAction.Disable, Account));
            Check((await Catalog.ListSecurityPrincipalsAsync(Token)).Items.Single(Item => Item.Name == Account.Name).Locked == true,
                "MySQL account lock must be reflected in the catalog.");
            await Apply(new SecurityChange(SecurityAction.Enable, Account));
            await Apply(new SecurityChange(SecurityAction.DropPrincipal, Account));
            await Apply(new SecurityChange(SecurityAction.DropPrincipal, Role));
            Console.WriteLine("PASS MySQL accounts, roles, password changes, database wildcard isolation, and column privileges");
        }
        finally
        {
            using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ExecuteAsync(Control, $"""
                DROP USER IF EXISTS {AccountSql}, {RoleSql};
                DROP DATABASE IF EXISTS {QuotedDatabase};
                DROP DATABASE IF EXISTS {QuotedShadow};
                SET GLOBAL partial_revokes = {Original};
                """, Cleanup.Token);
        }

        async Task Apply(SecurityChange Change, string? Secret = null)
        {
            var Statement = await Catalog.BuildSecurityStatementAsync(Change, Token);
            await Catalog.ExecuteSecurityStatementAsync(Statement, Secret, Token);
        }
    }

    private static async Task CheckSqlServerSecurityAsync(SqlServerCatalog Catalog, SqlServerSession Session, string Database,
        DatabaseObject Table, CancellationToken Token)
    {
        string Suffix = Guid.NewGuid().ToString("N")[..8];
        string Password = $"Sw-1!'\\{Guid.NewGuid():N}";
        string NextPassword = $"Sw-2!'\\{Guid.NewGuid():N}";
        var Login = new SecurityPrincipal($"SwLogin]{Suffix}", SecurityPrincipalKind.SqlLogin);
        var ServerRole = new SecurityPrincipal($"SwServerRole{Suffix}", SecurityPrincipalKind.ServerRole);
        var User = new SecurityPrincipal("Sales]Reader", SecurityPrincipalKind.DatabaseUser);
        var DbRole = new SecurityPrincipal("Sales Test Role", SecurityPrincipalKind.DatabaseRole);
        string LoginName = SqlServerLanguage.QuoteIdentifier(Login.Name);
        string ServerRoleName = SqlServerLanguage.QuoteIdentifier(ServerRole.Name);
        try
        {
            var Create = await Catalog.BuildSecurityStatementAsync(null, new SecurityChange(SecurityAction.CreateSqlLogin, Login), Token);
            Check(Create.NeedsPassword && Create.Preview.Contains(LoginName, StringComparison.Ordinal) &&
                Create.Preview.Contains("<password hidden>", StringComparison.Ordinal), "SQL login preview must quote the name and redact the password.");
            await Catalog.ExecuteSecurityStatementAsync(null, Create, Password, Token);
            await Apply(null, new SecurityChange(SecurityAction.CreateRole, ServerRole));
            var ServerPrincipals = (await Catalog.ListSecurityPrincipalsAsync(null, Token)).Items;
            Login = ServerPrincipals.Single(Item => Item.Name == Login.Name);
            ServerRole = ServerPrincipals.Single(Item => Item.Name == ServerRole.Name);
            await Apply(null, new SecurityChange(SecurityAction.AddRole, Login, ServerRole));
            await Apply(null, new SecurityChange(SecurityAction.Grant, ServerRole,
                Target: new SecurityPermissionTarget(SecurityPermissionScope.Server), Permission: "VIEW SERVER STATE"));
            var ServerDetails = await Catalog.ReadSecurityDetailsAsync(null, ServerRole, Token);
            Check(ServerDetails.Memberships.Any(Item => Item.Member == Login.Name) &&
                ServerDetails.Grants.Any(Item => Item.Permission == "VIEW SERVER STATE" && Item.Target == "Server"),
                "SQL Server must report the explicit server grant and members of a server role.");
            await Apply(null, new SecurityChange(SecurityAction.Disable, Login));
            Check((await Catalog.ListSecurityPrincipalsAsync(null, Token)).Items.Single(Item => Item.Name == Login.Name).Locked == true,
                "A disabled SQL login must be marked disabled.");
            await Apply(null, new SecurityChange(SecurityAction.Enable, Login));
            await Apply(null, new SecurityChange(SecurityAction.SetPassword, Login), NextPassword);
            string PasswordLiteral = "N'" + NextPassword.Replace("'", "''", StringComparison.Ordinal) + "'";
            string LoginLiteral = "N'" + Login.Name.Replace("'", "''", StringComparison.Ordinal) + "'";
            await CheckScalarAsync(Session,
                $"SELECT PWDCOMPARE({PasswordLiteral}, CONVERT(varbinary(256), LOGINPROPERTY({LoginLiteral}, 'PasswordHash')));", "1", Token);

            await Apply(Database, new SecurityChange(SecurityAction.CreateDatabaseUser, User, Login));
            await Apply(Database, new SecurityChange(SecurityAction.CreateRole, DbRole));
            var DatabasePrincipals = (await Catalog.ListSecurityPrincipalsAsync(Database, Token)).Items;
            User = DatabasePrincipals.Single(Item => Item.Name == User.Name);
            DbRole = DatabasePrincipals.Single(Item => Item.Name == DbRole.Name);
            await Apply(Database, new SecurityChange(SecurityAction.AddRole, User, DbRole));
            var ObjectTarget = new SecurityPermissionTarget(SecurityPermissionScope.Object, Database, Object: Table);
            await Apply(Database, new SecurityChange(SecurityAction.Grant, DbRole, Target: ObjectTarget, Permission: "SELECT", WithOption: true));
            var ColumnTarget = ObjectTarget with { Scope = SecurityPermissionScope.Column, Column = "id" };
            await Apply(Database, new SecurityChange(SecurityAction.Deny, User, Target: ColumnTarget, Permission: "SELECT"));
            var RoleDetails = await Catalog.ReadSecurityDetailsAsync(Database, DbRole, Token);
            var UserDetails = await Catalog.ReadSecurityDetailsAsync(Database, User, Token);
            Check(User.Details?.Contains(Login.Name, StringComparison.Ordinal) == true &&
                RoleDetails.Grants.Any(Item => Item.State == "GRANT WITH GRANT OPTION" && Item.Target?.Contains("Order]]Items") == true) &&
                UserDetails.Grants.Any(Item => Item.State == "DENY" && Item.Target?.EndsWith("([id])", StringComparison.Ordinal) == true) &&
                UserDetails.Memberships.Any(Item => Item.Role == DbRole.Name),
                "SQL Server must distinguish login mappings, roles, grants with grant option, and column denies.");
            await Apply(Database, new SecurityChange(SecurityAction.Revoke, User, Target: ColumnTarget, Permission: "SELECT"));
            Check((await Catalog.ReadSecurityDetailsAsync(Database, User, Token)).Grants.All(Item => Item.State != "DENY"),
                "A column revoke must remove the explicit deny.");
            var StaleDrop = await Catalog.BuildSecurityStatementAsync(Database,
                new SecurityChange(SecurityAction.DropPrincipal, DbRole with { Identity = "FF" }), Token);
            await ExpectAsync<SqlException>(() => Catalog.ExecuteSecurityStatementAsync(Database, StaleDrop, null, Token));
            await Apply(Database, new SecurityChange(SecurityAction.RemoveRole, User, DbRole));
            await Apply(Database, new SecurityChange(SecurityAction.DropPrincipal, User));
            await Apply(Database, new SecurityChange(SecurityAction.DropPrincipal, DbRole));
            await Apply(null, new SecurityChange(SecurityAction.RemoveRole, Login, ServerRole));
            await Apply(null, new SecurityChange(SecurityAction.DropPrincipal, Login));
            await Apply(null, new SecurityChange(SecurityAction.DropPrincipal, ServerRole));
            Console.WriteLine("PASS SQL Server logins, database users, roles, passwords, grants, denies, and stale identity checks");
        }
        finally
        {
            using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ExecuteAsync(Session, $"""
                IF USER_ID(N'Sales]Reader') IS NOT NULL DROP USER [Sales]]Reader];
                IF USER_ID(N'Sales Test Role') IS NOT NULL DROP ROLE [Sales Test Role];
                USE master;
                IF SUSER_ID(N'{Login.Name}') IS NOT NULL DROP LOGIN {LoginName};
                IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'{ServerRole.Name}' AND type = 'R')
                    DROP SERVER ROLE {ServerRoleName};
                """, Cleanup.Token);
            await Session.ChangeDatabaseAsync(Database, Cleanup.Token);
        }

        async Task Apply(string? ScopeArgument, SecurityChange Change, string? Secret = null)
        {
            var Statement = await Catalog.BuildSecurityStatementAsync(ScopeArgument, Change, Token);
            await Catalog.ExecuteSecurityStatementAsync(ScopeArgument, Statement, Secret, Token);
        }
    }
}

internal static partial class WindowChecks
{
    private static async Task CheckSecurityExplorerAsync(MainWindow Window, QueryPane Original, bool MySql)
    {
        var Tree = Find<TreeView>(Window, "ObjectTree");
        var Server = GetChildContainer(Window, Tree, 0);
        var Row = GetNodeRow(Window, Server);
        var Menu = Row.ContextMenu!;
        int MenuIndex = Menu.Items.IndexOf(Menu.Items.OfType<MenuItem>().Single(Item => Equals(Item.Header, "_Users and Permissions…")));
        var Tabs = Find<TabControl>(Window, "QueryTabs");
        var OriginalTab = (TabItem)Tabs.SelectedItem;
        int QueryTabs = Tabs.Items.OfType<TabItem>().Count(Item => Item.Content is QueryPane);
        await ClickContextActionAsync(Window, Row, Menu, MenuIndex);
        await WaitUntilAsync(() => (Tabs.SelectedItem as TabItem)?.Content is SecurityPane, "The security tool did not open.");
        var Tab = (TabItem)Tabs.SelectedItem;
        var Pane = (SecurityPane)Tab.Content;
        try
        {
            await WaitUntilAsync(() => Pane.PrincipalsGrid.Items.Count > 0 && Pane.PrincipalsGrid.IsEnabled, "Security principals did not load.");
            var Selected = Pane.PrincipalsGrid.Items.OfType<SecurityPrincipal>().First();
            Pane.PrincipalsGrid.SelectedItem = Selected;
            await WaitUntilAsync(() => Pane.PrincipalsGrid.IsEnabled && Pane.SelectionName.Text == Selected.DisplayName &&
                Pane.DetailNote.Text.Length > 0,
                "The selected principal's details did not load.");
            if (!MySql)
            {
                await Pane.SelectDatabaseAsync("tempdb");
                Program.Check(Pane.Database == "tempdb" && Pane.PrincipalsGrid.Items.OfType<SecurityPrincipal>()
                    .Any(Item => Item.Kind == SecurityPrincipalKind.DatabaseRole), "Selecting a SQL Server database must load its own roles.");
            }

            string Name = "sw_ui_" + Guid.NewGuid().ToString("N")[..8];
            string Password = "Sw-1!'\\" + Guid.NewGuid().ToString("N");
            string Statement = $"DROP USER IF EXISTS `{Name}`@`localhost`;";
            var Interaction = Window.Dispatcher.InvokeAsync(async () =>
            {
                await WaitUntilAsync(() => Application.Current.Windows.OfType<SecurityChangeDialog>().Any(Item => Item.IsVisible),
                    "The security change dialog did not open.");
                var Dialog = Application.Current.Windows.OfType<SecurityChangeDialog>().Single(Item => Item.IsVisible);
                try
                {
                    if (MySql)
                    {
                        Dialog.NameInput.Text = Name;
                        Dialog.PasswordInput.Password = Password;
                        Click(Dialog.ReviewButton);
                        await WaitUntilAsync(() => Dialog.ApplyButton.IsVisible, "The security preview did not open.");
                        Program.Check(Dialog.SqlPreview.IsReadOnly && Dialog.SqlPreview.Text.Contains(Name, StringComparison.Ordinal) &&
                            Dialog.SqlPreview.Text.Contains("<password hidden>", StringComparison.Ordinal) &&
                            !Dialog.SqlPreview.Text.Contains(Password, StringComparison.Ordinal) && !Dialog.ApplyButton.IsDefault,
                            "Security Apply must require explicit confirmation and hide the password.");
                        Click(Dialog.ApplyButton);
                    }
                    else
                    {
                        Program.Check(Dialog.RelatedRow.IsVisible && Dialog.RelatedPicker.Items.Count != 0 &&
                            Dialog.ContextText.Text.Contains("tempdb", StringComparison.Ordinal),
                            "The SQL Server database user form must show the database and available logins.");
                    }
                }
                finally
                {
                    if (Dialog.IsVisible)
                    {
                        Dialog.Close();
                    }
                }
            }, DispatcherPriority.Background);
            Click(Pane.NewButton);
            await await Interaction;
            if (MySql)
            {
                try
                {
                    await WaitUntilAsync(() => Pane.PrincipalsGrid.Items.OfType<SecurityPrincipal>().Any(Item => Item.Name == Name),
                        "Creating a MySQL user from the tool must refresh the visible accounts.");
                    Program.Check(Tabs.Items.OfType<TabItem>().Count(Item => Item.Content is QueryPane) == QueryTabs,
                        "Security changes must stay outside the query workspace.");
                    await CheckPermissionPreviewAsync(Window, Pane, Name, Original.Server!.Preferences.Database, MySql: true);
                }
                finally
                {
                    Tabs.SelectedItem = OriginalTab;
                    await ExecuteAsync(Window, Original, Statement);
                }
            }
            else
            {
                await CheckPermissionPreviewAsync(Window, Pane, "guest", "tempdb", MySql: false);
            }
        }
        finally
        {
            MainWindow.CloseQueryCommand.Execute(Tab, Window);
            await WaitUntilAsync(() => !Tabs.Items.Contains(Tab), "The security workspace tab did not close.");
            Tabs.SelectedItem = OriginalTab;
        }
        Console.WriteLine($"PASS {(MySql ? "MySQL" : "SQL Server")} Users and Permissions workspace");
    }

    private static async Task CheckPermissionPreviewAsync(MainWindow Window, SecurityPane Pane, string Name, string Database, bool MySql)
    {
        Pane.PrincipalsGrid.SelectedItem = Pane.PrincipalsGrid.Items.OfType<SecurityPrincipal>().Single(Item => Item.Name == Name);
        await WaitUntilAsync(() => Pane.PermissionsButton.IsEnabled, "The selected principal's permission editor did not become available.");
        var Interaction = Window.Dispatcher.InvokeAsync(async () =>
        {
            var Dialog = Application.Current.Windows.OfType<SecurityChangeDialog>().Single(Item => Item.IsVisible);
            try
            {
                await WaitUntilAsync(() => Dialog.ReviewButton.IsEnabled && Dialog.PermissionPicker.Items.Count != 0,
                    "The database permission choices did not load.");
                if (MySql)
                {
                    Dialog.DatabasePicker.SelectedItem = Database;
                    await WaitUntilAsync(() => Dialog.ReviewButton.IsEnabled && Dialog.PermissionPicker.Items.Count != 0,
                        "Changing the MySQL database did not load its privilege choices.");
                }
                string Permission = MySql ? "SELECT" : "CONNECT";
                Dialog.PermissionPicker.SelectedItem = Permission;
                Click(Dialog.ReviewButton);
                await WaitUntilAsync(() => Dialog.ApplyButton.IsVisible, "A database permission should generate a preview.");
                Program.Check(Dialog.SqlPreview.Text.StartsWith($"GRANT {Permission} ", StringComparison.Ordinal) &&
                    Dialog.SqlPreview.Text.Contains(Name, StringComparison.Ordinal),
                    "The permission editor must preview the selected privilege and principal.");
            }
            finally
            {
                Dialog.Close();
            }
        }, DispatcherPriority.Background);
        Click(Pane.PermissionsButton);
        await await Interaction;
    }
}
