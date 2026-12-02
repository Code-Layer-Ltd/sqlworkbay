using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static void CheckCurrentStatements()
    {
        const string mysql = "SELECT ';';\r\n-- next ;\r\nSELECT REPLACE(" + "\u0060a;b\u0060" + ", ';', '');";
        Expect(DatabaseEngine.MySql, mysql, "REPLACE", "-- next ;\r\nSELECT REPLACE(" + "\u0060a;b\u0060" + ", ';', '');");
        Expect(DatabaseEngine.MySql, mysql, "-- next", null);
        const string mysqlAmbiguousEscapes = @"SELECT 'a\'; SELECT 2;";
        Expect(DatabaseEngine.MySql, mysqlAmbiguousEscapes, "SELECT", null);
        const string mysqlAnsiQuotes = """SELECT "a\"; SELECT 2 AS value";""";
        Expect(DatabaseEngine.MySql, mysqlAnsiQuotes, "value", null);
        const string mysqlCompound = "CREATE DEFINER='alice'@'localhost' PROCEDURE p() BEGIN SELECT 1; UPDATE t SET n = 2; END;";
        Expect(DatabaseEngine.MySql, mysqlCompound, "UPDATE", null);
        Expect(DatabaseEngine.MySql, "DELIMITER $$\nSELECT 2;\nSELECT 3$$", "SELECT 2", null);
        Expect(DatabaseEngine.MySql, "/*! SELECT 1; */; SELECT 2;", "SELECT 2", null);
        Expect(DatabaseEngine.MySql, "SELECT 1;\n\nSELECT 2;", "\nSELECT 2", null);

        const string postgres = "DO $body$ BEGIN PERFORM 'a;b'; PERFORM 2; END $body$;\nSELECT 3;";
        Expect(DatabaseEngine.PostgreSql, postgres, "PERFORM 2", "DO $body$ BEGIN PERFORM 'a;b'; PERFORM 2; END $body$;");
        Expect(DatabaseEngine.PostgreSql, "SELECT 1; /* outer /* nested; */ comment */ SELECT E'foo\\';bar';",
            "bar", "/* outer /* nested; */ comment */ SELECT E'foo\\';bar';");
        const string postgresAtomic = "CREATE FUNCTION f() RETURNS integer LANGUAGE SQL BEGIN ATOMIC SELECT 1; SELECT 2; END;";
        Expect(DatabaseEngine.PostgreSql, postgresAtomic, "SELECT 2", null);
        Expect(DatabaseEngine.PostgreSql, "COPY t FROM STDIN;\nSELECT 2;", "SELECT 2", null);

        const string sqlServerBlock = "IF 1 = 1 BEGIN SELECT ';'; SELECT 2; END";
        string sqlServer = "SELECT '[a;b]';\r\nGO 3\r\n" + sqlServerBlock + "\r\nSELECT 3";
        Expect(DatabaseEngine.SqlServer, sqlServer, "SELECT 2", sqlServerBlock);
        Expect(DatabaseEngine.SqlServer, sqlServer, "SELECT 3", "SELECT 3");
        Expect(DatabaseEngine.SqlServer, sqlServer, "GO 3", null);
        Expect(DatabaseEngine.SqlServer, "SELECT 1\nSELECT 2", "SELECT 2", "SELECT 2");
        Expect(DatabaseEngine.SqlServer, "SELECT 1;\nGO\nSELECT 'incomplete;\nDROP TABLE t", "DROP TABLE", null);

        const string sqliteTrigger = "CREATE TRIGGER tr AFTER INSERT ON t BEGIN INSERT INTO log VALUES ('a;b'); UPDATE t SET i = 3; END;";
        Expect(DatabaseEngine.Sqlite, sqliteTrigger + "\nSELECT 4", "UPDATE", sqliteTrigger);
        Expect(DatabaseEngine.Sqlite, sqliteTrigger + "\nSELECT 4", "SELECT 4", "SELECT 4");
        Expect(DatabaseEngine.Sqlite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT 1; SELECT 2;", "SELECT 2", null);
        Expect(DatabaseEngine.Sqlite, "SELECT ';';\n-- nothing; ", "nothing", null);
        Expect(DatabaseEngine.Sqlite, "SELECT 1;\nSELECT 2 -- inline;", "SELECT 2", "SELECT 2 -- inline;");

        Expect(DatabaseEngine.Mdb, "SELECT * FROM [a;b];\r\n/* comment ; */ SELECT * FROM [logs];", "[logs]",
            "/* comment ; */ SELECT * FROM [logs];");
        Check(DatabaseProviders.Get(DatabaseEngine.Odbc).Dialect.FindCurrentStatement is null &&
            DatabaseProviders.Get(DatabaseEngine.OleDb).Dialect.FindCurrentStatement is null,
            "A generic connection must not infer the dialect for executing a fragment.");
        Console.WriteLine("PASS provider-aware current statements, comments, delimiter boundaries, and compound SQL");

        static void Expect(DatabaseEngine engine, string sql, string marker, string? expected)
        {
            int position = sql.IndexOf(marker, StringComparison.Ordinal);
            Check(position >= 0, "The test caret must be inside the fixture.");
            var range = DatabaseProviders.Get(engine).Dialect.FindCurrentStatement!(sql, position, CancellationToken.None);
            string? actual = range is { } span ? sql[span.Start..span.End] : null;
            Check(actual == expected, $"{engine} at '{marker}' chose '{actual ?? "<none>"}' instead of '{expected ?? "<none>"}'.");
        }
    }
}
