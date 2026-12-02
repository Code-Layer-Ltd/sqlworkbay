using System.IO;
using Microsoft.Data.Sqlite;
using SqlWorkbay.Core;
using SqlWorkbay.Sqlite;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static async Task CheckSqliteAsync()
    {
        var Dialect = DatabaseProviders.Get(DatabaseEngine.Sqlite).Dialect;
        const string Script = "PRAGMA user_version; SELECT sqlite_version(), 0x1f, 1_000.0, X'ff', ?12, `DROP` FROM t;";
        var Tokens = Dialect.Tokenize(Script, default)
            .Select(Token => (Script.Substring(Token.Start, Token.Length), Token.Kind)).ToArray();
        Check(Tokens.Contains(("PRAGMA", SqlTokenKind.Keyword)) &&
            Tokens.Contains(("sqlite_version", SqlTokenKind.Function)) && Tokens.Contains(("0x1f", SqlTokenKind.Number)) &&
            Tokens.Contains(("1_000.0", SqlTokenKind.Number)) && Tokens.Contains(("X'ff'", SqlTokenKind.String)) &&
            Tokens.Contains(("?12", SqlTokenKind.Variable)) && Tokens.Contains(("`DROP`", SqlTokenKind.QuotedIdentifier)) &&
            !Dialect.MayChangeSchema(Script) && Dialect.MayChangeSchema("ATTACH 'store.db' AS archive;"),
            "The SQLite dialect must recognize native tokens and schema commands.");

        var Fixture = Directory.CreateTempSubdirectory("sqlworkbay-sqlite-");
        try
        {
            string FilePath = WriteSqliteFixture(Fixture.FullName);
            var Catalog = new SqliteCatalog(FilePath);
            string Database = (await Catalog.ListDatabasesAsync(default)).Single();
            var Objects = await Catalog.ListObjectsAsync(Database, default);
            var Table = Objects.Single(Item => Item.Kind == DatabaseObjectKind.Table);
            var View = Objects.Single(Item => Item.Kind == DatabaseObjectKind.View);
            var Columns = await Catalog.ListColumnsAsync(Database, Table.Schema, Table.Name, default);
            Check(Database == Path.GetFileName(FilePath) && Table.DatabaseName == Database && Table.Schema == "main" &&
                SqliteStatements.QualifiedName(Table) == "\"main\".\"Order \"\"Items\"" && View.Name == "Recent orders" &&
                Columns.Select(Column => Column.Name).SequenceEqual(["Id", "Label", "Payload", "Label length"]) &&
                Columns[2].Definition == "BLOB" &&
                (await Catalog.ListColumnsAsync(Database, View.Schema, View.Name, default)).Single().Name == "Label",
                "SQLite must expose qualified file tables, views, and typed columns, including generated columns.");

            await using var Session = await Catalog.ConnectAsync(Database, default);
            Check(Session.IsConnected && Session.CurrentDatabase == Database && Session.ServerVersion.Length > 0,
                "SQLite must report the attached file and SQLite library version.");
            string Qualified = SqliteStatements.QualifiedName(Table);
            var Updates = new List<QueryUpdate>();
            var Result = await Session.ExecuteAsync($"SELECT Label, Payload FROM {Qualified} ORDER BY Id;", CollectAsync,
                default, DefaultSelectLimit: 1);
            var Row = Updates.OfType<RowsReceived>().SelectMany(Batch => Batch.Rows).Single();
            Check(Result.RowsRead == 2 && Result.RowsRetained == 1 && !Result.PreviewLimited &&
                Row[0] == "first; item" && Row[1] == "0xDEADBEEF",
                "SQLite must stream text and BLOB values and retain only the configured preview rows.");

            Updates.Clear();
            var BatchResult = await Session.ExecuteAsync($$"""
                CREATE TRIGGER set_label AFTER INSERT ON {{SqliteStatements.QuoteIdentifier(Table.Name)}}
                BEGIN
                    UPDATE {{SqliteStatements.QuoteIdentifier(Table.Name)}} SET Label = 'new; item' WHERE Id = NEW.Id;
                END;
                INSERT INTO {{Qualified}} (Label) VALUES ('third');
                SELECT Label FROM {{Qualified}} WHERE Id = 3;
                SELECT 4, zeroblob(150)
                """, CollectAsync, default);
            var BatchRows = Updates.OfType<RowsReceived>().SelectMany(Batch => Batch.Rows).ToArray();
            Check(BatchResult.ResultSetCount == 2 && BatchResult.RowsAffected == 1 && BatchResult.PreviewLimited &&
                BatchRows.Select(Value => Value[0]).SequenceEqual(["new; item", "4"]) &&
                BatchRows[1][1] == "0x" + new string('0', 256) + "…" && BatchRows[1].IsTruncated(1),
                "SQLite must keep triggers and literal semicolons intact in batches and format computed BLOBs.");

            using var Cancel = new CancellationTokenSource();
            await ExpectAsync<OperationCanceledException>(() => Session.ExecuteAsync($"SELECT * FROM {Qualified}; DELETE FROM {Qualified};",
                _ => new ValueTask(Cancel.CancelAsync()), Cancel.Token));

            using var RunningCancel = new CancellationTokenSource();
            await ExpectAsync<OperationCanceledException>(() => Session.ExecuteAsync("""
                SELECT 1;
                WITH RECURSIVE ticks(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM ticks WHERE n < 100000000)
                SELECT sum(n) FROM ticks;
                """, Update =>
                {
                    if (Update is ResultFinished)
                    {
                        RunningCancel.CancelAfter(TimeSpan.FromMilliseconds(100));
                    }
                    return ValueTask.CompletedTask;
                }, RunningCancel.Token).WaitAsync(TimeSpan.FromSeconds(5)));

            Updates.Clear();
            await Session.ExecuteAsync($"SELECT count(*) FROM {Qualified};", CollectAsync, default);
            Check(Updates.OfType<RowsReceived>().SelectMany(Batch => Batch.Rows).Single()[0] == "3",
                "Cancelling a SQLite batch must skip pending writes and leave the session usable.");

            string MissingPath = Path.Combine(Fixture.FullName, "missing.sqlite");
            await ExpectAsync<SqliteException>(() => new SqliteCatalog(MissingPath).ConnectAsync(null, default));
            Check(!File.Exists(MissingPath), "Opening a missing SQLite file must leave the path absent.");
            string InvalidPath = Path.Combine(Fixture.FullName, "invalid.sqlite");
            await File.WriteAllTextAsync(InvalidPath, "This file does not contain a SQLite database.");
            await ExpectAsync<SqliteException>(() => new SqliteCatalog(InvalidPath).ConnectAsync(null, default));
            Console.WriteLine("PASS SQLite file validation, catalog, quoted identifiers, query batches, results, and cancellation");

            ValueTask CollectAsync(QueryUpdate Update)
            {
                Updates.Add(Update);
                return ValueTask.CompletedTask;
            }
        }
        finally
        {
            Fixture.Delete(recursive: true);
        }
    }

    internal static string WriteSqliteFixture(string Directory)
    {
        string FilePath = Path.Combine(Directory, "orders; sample.sqlite");
        var Options = new SqliteConnectionStringBuilder { DataSource = FilePath, Pooling = false };
        using var Connection = new SqliteConnection(Options.ToString());
        Connection.Open();
        using var Command = Connection.CreateCommand();
        Command.CommandText = """
            CREATE TABLE "Order ""Items" (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Label TEXT,
                Payload BLOB,
                "Label length" INTEGER GENERATED ALWAYS AS (length(Label))
            );
            INSERT INTO "Order ""Items" (Label, Payload) VALUES ('first; item', X'DEADBEEF'), ('second item', NULL);
            CREATE INDEX "Lookup by label" ON "Order ""Items" (Label);
            CREATE VIEW "Recent orders" AS SELECT Label FROM "Order ""Items";
            """;
        Command.ExecuteNonQuery();
        return FilePath;
    }
}
