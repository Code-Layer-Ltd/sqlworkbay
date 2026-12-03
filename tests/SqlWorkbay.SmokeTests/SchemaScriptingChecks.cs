using System.IO;
using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.App;
using SqlWorkbay.Core;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckSchemaExportFormattingAsync()
    {
        string FilePath = Path.GetTempFileName();
        try
        {
            foreach (var (Engine, Sql) in new[]
            {
                (DatabaseEngine.MySql, "-- schema export\nCREATE VIEW `v` AS select a,b from `t` where a=1 and b=2;\n"),
                (DatabaseEngine.SqlServer, "-- schema export\nCREATE VIEW [dbo].[v] AS select a,b from [dbo].[t] where a=1 and b=2;\nGO\n")
            })
            {
                var Provider = DatabaseProviders.Get(Engine);
                var Format = Provider.FormatSql(Sql, 0, 0);
                await MainWindow.SaveSchemaExportAsync(Provider, FilePath, Sql, CancellationToken.None);
                string Saved = await File.ReadAllTextAsync(FilePath);
                Check(Format is { } Result && Saved == Result.Text && Provider.FormatSql(Saved, 0, 0) is null,
                    $"{Provider.Name} exports must use the same formatting as the editor.");
            }

            const string Routine = "DELIMITER //\nCREATE PROCEDURE p() BEGIN select 1; END//\nDELIMITER ;\n";
            await MainWindow.SaveSchemaExportAsync(DatabaseProviders.Get(DatabaseEngine.MySql), FilePath, Routine, CancellationToken.None);
            Check(await File.ReadAllTextAsync(FilePath) == Routine, "Preserve delimiter scripts the editor formatter leaves unchanged.");
        }
        finally
        {
            File.Delete(FilePath);
        }
        Console.WriteLine("PASS schema export uses the editor SQL formatter");
    }

    private static async Task CheckMySqlStyleScriptingAsync(DatabaseConnection Connection, IDatabaseSession Session, string Database,
        CancellationToken Token)
    {
        string Suffix = Guid.NewGuid().ToString("N")[..8];
        string Parent = $"ddl_z_{Suffix}";
        string Child = $"ddl_a_{Suffix}";
        string Inner = $"ddl_view_z_{Suffix}";
        string Outer = $"ddl_view_a_{Suffix}";
        string Routine = $"ddl_proc_{Suffix}";
        string Drop = $"""
            DROP PROCEDURE IF EXISTS {Routine};
            DROP VIEW IF EXISTS {Outer}, {Inner};
            DROP TABLE IF EXISTS {Child}, {Parent};
            """;
        try
        {
            await ExecuteAsync(Session, $"""
                CREATE TABLE {Parent} (id int PRIMARY KEY, label varchar(50) DEFAULT '(a,b)',
                    UNIQUE KEY ix_label (label(12) DESC) COMMENT 'fixture index');
                CREATE TABLE {Child} (id int PRIMARY KEY, parent_id int, CONSTRAINT fk_{Suffix}
                    FOREIGN KEY (parent_id) REFERENCES {Parent}(id) ON DELETE CASCADE);
                CREATE VIEW {Inner} AS SELECT id FROM {Parent};
                CREATE VIEW {Outer} AS SELECT id FROM {Inner};
                CREATE PROCEDURE {Routine}() BEGIN SELECT 1; SELECT 2; END;
                INSERT INTO {Parent} (id) VALUES (9);
                """, Token);
            var Candidates = await Connection.ListScriptObjectsAsync(Database, null, Token);
            var Selected = Candidates.Where(Item => Item.Name.EndsWith(Suffix, StringComparison.Ordinal)).ToArray();
            Check(Selected.Length == 5, "Schema scripting must list tables, views, and stored programs.");
            var Procedure = Selected.Single(Item => Item.Name == Routine);
            Check((await Connection.ListDatabaseRoutinesAsync(Database, Token)).Contains(Procedure),
                "A database-wide metadata request must include the same routine as the schema folder.");
            string Draft = await Connection.ScriptCreateAsync(Procedure, Token);
            string FullExport = await Connection.ExportSchemaAsync(Selected, Token);
            Check(FullExport.Contains("DELIMITER //", StringComparison.Ordinal) &&
                FullExport.Contains("SET SESSION sql_mode", StringComparison.Ordinal) &&
                !FullExport.Contains("INSERT INTO", StringComparison.Ordinal),
                "The SQL file must preserve compound routine bodies and contain schema only.");
            string Export = await Connection.ExportSchemaAsync(Selected.Where(Item => Item != Procedure).ToArray(), Token);
            int InnerPosition = Export.IndexOf($"VIEW `{Inner}`", StringComparison.Ordinal);
            int ParentPosition = Export.IndexOf($"CREATE TABLE `{Parent}`", StringComparison.Ordinal);
            Check(InnerPosition >= 0 && InnerPosition < Export.IndexOf($"VIEW `{Outer}`", StringComparison.Ordinal) &&
                ParentPosition >= 0 && ParentPosition < Export.IndexOf($"ALTER TABLE `{Child}` ADD CONSTRAINT", StringComparison.Ordinal),
                "Export must create view dependencies first and add foreign keys after their tables.");
            await ExecuteAsync(Session, Drop, Token);
            await ExecuteAsync(Session, Export, Token);
            await ExecuteAsync(Session, Draft, Token);
            var ParentTable = Selected.Single(Item => Item.Name == Parent);
            var Indexes = await Connection.ListTableMembersAsync(ParentTable, CatalogPart.Indexes, Token);
            string IndexScript = await Connection.ScriptIndexCreateAsync(ParentTable, Indexes.Single(Index => Index.Name == "ix_label"), Token);
            await ExecuteAsync(Session, $"DROP INDEX ix_label ON {Parent};", Token);
            await ExecuteAsync(Session, IndexScript, Token);
            await CheckScalarAsync(Session, $"SELECT COUNT(*) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{Parent}' AND INDEX_NAME = 'ix_label' AND NON_UNIQUE = 0 AND SUB_PART = 12 AND INDEX_COMMENT = 'fixture index';",
                "1", Token);
            await CheckScalarAsync(Session, $"SELECT COUNT(*) FROM {Outer};", "0", Token);
            await CheckScalarAsync(Session, $"SELECT COUNT(*) FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() AND CONSTRAINT_NAME = 'fk_{Suffix}' AND DELETE_RULE = 'CASCADE';",
                "1", Token);
            Console.WriteLine("PASS MySQL-family CREATE drafts and schema export round trip");
            await CheckRowActionsAsync(Connection, Session, Database, Mysql: true, Token);
        }
        finally
        {
            using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ExecuteAsync(Session, Drop, Cleanup.Token);
        }
    }

    private static async Task CheckSqlServerScriptingAsync(SqlServerConnectionOptions Options, SqlServerSession Session,
        string Database, CancellationToken Token)
    {
        var Preferences = new ConnectionPreferences(Options.Host, Options.Port ?? 0, Options.User, Database,
            Options.TrustServerCertificate ? ConnectionTlsMode.RequireEncryption : ConnectionTlsMode.VerifyIdentity, "",
            DatabaseEngine.SqlServer, Options.IntegratedSecurity, Options.CertificateHostName);
        var Connection = DatabaseProviders.Get(DatabaseEngine.SqlServer).CreateConnection(new(Preferences, Options.Password));
        const string Drop = """
            DROP VIEW [export]]demo].[a_outer], [export]]demo].[z_inner];
            DROP PROCEDURE [export]]demo].[report];
            DROP TABLE [export]]demo].[child], [export]]demo].[parent];
            DROP SCHEMA [export]]demo];
            """;
        await ExecuteAsync(Session, """
            SET QUOTED_IDENTIFIER ON;
            GO
            CREATE SCHEMA [export]]demo];
            GO
            CREATE TABLE [export]]demo].[parent] (
                id int IDENTITY(5,2) NOT NULL,
                label nvarchar(80) CONSTRAINT DF_label DEFAULT (N'new') NULL,
                rev rowversion NOT NULL,
                CONSTRAINT PK_Export PRIMARY KEY NONCLUSTERED (id DESC)
            );
            CREATE UNIQUE CLUSTERED INDEX IX_parent ON [export]]demo].[parent] (id);
            CREATE NONCLUSTERED INDEX IX_label_export ON [export]]demo].[parent] (label DESC) INCLUDE (rev) WHERE label IS NOT NULL;
            CREATE TABLE [export]]demo].[child] (
                id int PRIMARY KEY, parent_id int, score int CHECK (score >= 0),
                CONSTRAINT FK_Export FOREIGN KEY (parent_id) REFERENCES [export]]demo].[parent](id) ON DELETE CASCADE
            );
            GO
            CREATE VIEW [export]]demo].[z_inner] AS SELECT id FROM [export]]demo].[parent];
            GO
            CREATE VIEW [export]]demo].[a_outer] AS SELECT id FROM [export]]demo].[z_inner];
            GO
            CREATE PROCEDURE [export]]demo].[before_rename] AS SELECT id FROM [export]]demo].[a_outer];
            GO
            EXEC sys.sp_rename N'[export]]demo].[before_rename]', N'report', N'OBJECT';
            INSERT [export]]demo].[parent] DEFAULT VALUES;
            """, Token);
        var Objects = await Connection.ListScriptObjectsAsync(Database, "export]demo", Token);
        Check(Objects.Count == 5 && Objects.All(Item => Item.Schema == "export]demo"), "Export from a schema must list only its objects.");
        Check((await Connection.ListDatabaseRoutinesAsync(Database, Token)).Contains(Objects.Single(Item => Item.Name == "report")),
            "The database-wide metadata request must find routines across schemas.");
        string Draft = await Connection.ScriptCreateAsync(Objects.Single(Item => Item.Name == "report"), Token);
        Check(Draft.Contains("CREATE PROCEDURE [export]]demo].[report]", StringComparison.Ordinal) &&
            !Draft.Contains("before_rename", StringComparison.Ordinal), "CREATE drafts must use the current quoted object name.");
        string Script = await Connection.ExportSchemaAsync(Objects, Token);
        await ExecuteAsync(Session, Drop, Token);
        await ExecuteAsync(Session, Script, Token);
        var Table = Objects.Single(Item => Item.Name == "parent");
        var Indexes = await Connection.ListTableMembersAsync(Table, CatalogPart.Indexes, Token);
        string IndexScript = await Connection.ScriptIndexCreateAsync(Table, Indexes.Single(Index => Index.Name == "IX_label_export"), Token);
        await ExecuteAsync(Session, "DROP INDEX IX_label_export ON [export]]demo].[parent];", Token);
        await ExecuteAsync(Session, IndexScript, Token);
        Check(IndexScript.Contains("INCLUDE ([rev])", StringComparison.Ordinal) && IndexScript.Contains("WHERE", StringComparison.Ordinal),
            "The CREATE script must retain the selected index's included columns and filter.");
        string KeyScript = await Connection.ScriptIndexCreateAsync(Table, Indexes.Single(Index => Index.Name == "PK_Export"), Token);
        Check(KeyScript.Contains("ADD CONSTRAINT [PK_Export] PRIMARY KEY NONCLUSTERED ([id] DESC)", StringComparison.Ordinal),
            "Script as CREATE must preserve a primary-key index as a named constraint.");
        await CheckScalarAsync(Session, "SELECT COUNT(*) FROM [export]]demo].[a_outer];", "0", Token);
        await CheckScalarAsync(Session, "INSERT [export]]demo].[parent] OUTPUT inserted.id DEFAULT VALUES;", "5", Token);
        await CheckScalarAsync(Session, "EXEC [export]]demo].[report];", "5", Token);
        await CheckScalarAsync(Session, "SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'FK_Export' AND delete_referential_action_desc = 'CASCADE';",
            "1", Token);
        Console.WriteLine("PASS SQL Server CREATE drafts and schema export round trip");
        await CheckRowActionsAsync(Connection, Session, Database, Mysql: false, Token);
    }
}

internal static partial class WindowChecks
{
    private static void CheckSchemaExportSelection()
    {
        var Server = new WorkbayServer(new(new("localhost", 3306, "fixture", "shop", default, "", DatabaseEngine.MySql), ""));
        var Table = new DatabaseObject("shop", "orders", DatabaseObjectKind.Table);
        var View = new DatabaseObject("shop", "active_orders", DatabaseObjectKind.View);
        var Dialog = new SchemaExportDialog(Server, "shop", null, [View, Table]);
        var Objects = (ListBox)Dialog.FindName("ObjectList");
        var Export = (Button)Dialog.FindName("ExportButton");
        Program.Check(Dialog.SelectedObjects.SequenceEqual([Table, View]) && Export.IsEnabled,
            "The schema export dialog must start with all objects selected.");
        Objects.UnselectAll();
        Program.Check(!Export.IsEnabled, "An empty selection must disable schema export.");
        Objects.SelectedIndex = 1;
        Program.Check(Dialog.SelectedObjects.SequenceEqual([View]) && Export.IsEnabled, "Export must retain the user's subset.");
        Dialog.Close();
        Console.WriteLine("PASS schema export object selection");
    }
}
