using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static void CheckLiveSyntax()
    {
        foreach (var Engine in new[] { DatabaseEngine.MySql, DatabaseEngine.MariaDb, DatabaseEngine.PostgreSql,
            DatabaseEngine.Sqlite, DatabaseEngine.Mdb, DatabaseEngine.SqlServer })
        {
            Expect(Engine, "SELECT 1;\r\nSELECT 2 + FROM missing_table;", "FROM");
            Expect(Engine, "SELECT '(' AS value; -- )\nSELECT (2 + 3) FROM missing_table;", null);
            Expect(Engine, "SELECT 1 FROM missing_table WHERE", "WHERE");
        }
        Expect(DatabaseEngine.SqlServer, "SELECT 1;\r\nGO 2\r\nSELECT 2 + FROM missing_table;", "FROM");
        Expect(DatabaseEngine.SqlServer, "SELECT 1;\r\nGO 2\r\nSELECT 2;", null);
        Expect(DatabaseEngine.SqlServer, "SELECT 1;\r\n  GO 0  ", "GO 0");
        Expect(DatabaseEngine.PostgreSql, "SELECT FROM missing_table; SELECT $$a ( ' $$; SELECT 1 AS FROM;", null);
        Expect(DatabaseEngine.Sqlite, "SELECT 1 /* trailing comment", null);
        Expect(DatabaseEngine.MySql, "SELECT /*!80000 ( */ 1 /*!80000 ) */;", null);
        Expect(DatabaseEngine.MySql, @"SELECT 'a\'; SELECT 2;", null);
        Expect(DatabaseEngine.MySql, "dete from `schedule`", "dete");
        Expect(DatabaseEngine.MySql, "SELECT 1; -- next statement\r\nDETE /* comment */ FROM `schedule`;", "DETE");
        Expect(DatabaseEngine.MySql, "SELECT dete FROM `schedule`; DELETE FROM `schedule` WHERE id = 1;", null);
        Expect(DatabaseEngine.MySql, "delete from `scheduleddd`sss\\\r\nddd;", "\\");
        Expect(DatabaseEngine.MySql, "delete from `scheduleddd`sss\r\nddd;", "ddd");
        var MySql = DatabaseProviders.Get(DatabaseEngine.MySql).Dialect;
        const string QualifiedDelete = "DELETE QUICK FROM `daily`.`sched``ule` AS s WHERE s.id = 1;";
        Check(MySql.Analyze(QualifiedDelete, default) == new SqlAnalysis(null, new SqlTableReference("daily", "sched`ule",
                new SqlTextSpan(QualifiedDelete.IndexOf("`sched", StringComparison.Ordinal), "`sched``ule`".Length))) &&
            MySql.Analyze("DELETE FROM s USING schedule AS s WHERE s.id = 1;", default) == default,
            "A single-table DELETE should expose its qualified target. A multi-table DELETE may begin with an alias.");
        Console.WriteLine("PASS local SQL syntax checks across six dialects, including batches, comments, and dialect-specific valid SQL");

        static void Expect(DatabaseEngine Engine, string Sql, string? Expected)
        {
            var Range = DatabaseProviders.Get(Engine).Dialect.Analyze(Sql, CancellationToken.None).SyntaxError?.Range;
            var Actual = Range is { } Span ? Sql[Span.Start..Span.End] : null;
            Check(Actual == Expected, $"{Engine} marked '{Actual ?? "<none>"}' instead of '{Expected ?? "<none>"}' in {Sql}");
        }
    }

    private static void CheckCurrentStatements()
    {
        const string Mysql = "SELECT ';';\r\n-- next ;\r\nSELECT REPLACE(" + "\u0060a;b\u0060" + ", ';', '');";
        Expect(DatabaseEngine.MySql, Mysql, "REPLACE", "-- next ;\r\nSELECT REPLACE(" + "\u0060a;b\u0060" + ", ';', '');");
        Expect(DatabaseEngine.MySql, Mysql, "-- next", null);
        const string MysqlAmbiguousEscapes = @"SELECT 'a\'; SELECT 2;";
        Expect(DatabaseEngine.MySql, MysqlAmbiguousEscapes, "SELECT", null);
        const string MysqlAnsiQuotes = """SELECT "a\"; SELECT 2 AS value";""";
        Expect(DatabaseEngine.MySql, MysqlAnsiQuotes, "value", null);
        const string MysqlCompound = "CREATE DEFINER='alice'@'localhost' PROCEDURE p() BEGIN SELECT 1; UPDATE t SET n = 2; END;";
        Expect(DatabaseEngine.MySql, MysqlCompound, "UPDATE", null);
        Expect(DatabaseEngine.MySql, "DELIMITER $$\nSELECT 2;\nSELECT 3$$", "SELECT 2", null);
        Expect(DatabaseEngine.MySql, "/*! SELECT 1; */; SELECT 2;", "SELECT 2", null);
        Expect(DatabaseEngine.MySql, "SELECT 1;\n\nSELECT 2;", "\nSELECT 2", null);

        const string Postgres = "DO $body$ BEGIN PERFORM 'a;b'; PERFORM 2; END $body$;\nSELECT 3;";
        Expect(DatabaseEngine.PostgreSql, Postgres, "PERFORM 2", "DO $body$ BEGIN PERFORM 'a;b'; PERFORM 2; END $body$;");
        Expect(DatabaseEngine.PostgreSql, "SELECT 1; /* outer /* nested; */ comment */ SELECT E'foo\\';bar';",
            "bar", "/* outer /* nested; */ comment */ SELECT E'foo\\';bar';");
        const string PostgresAtomic = "CREATE FUNCTION f() RETURNS integer LANGUAGE SQL BEGIN ATOMIC SELECT 1; SELECT 2; END;";
        Expect(DatabaseEngine.PostgreSql, PostgresAtomic, "SELECT 2", null);
        Expect(DatabaseEngine.PostgreSql, "COPY t FROM STDIN;\nSELECT 2;", "SELECT 2", null);

        const string SqlServerBlock = "IF 1 = 1 BEGIN SELECT ';'; SELECT 2; END";
        string SqlServer = "SELECT '[a;b]';\r\nGO 3\r\n" + SqlServerBlock + "\r\nSELECT 3";
        Expect(DatabaseEngine.SqlServer, SqlServer, "SELECT 2", SqlServerBlock);
        Expect(DatabaseEngine.SqlServer, SqlServer, "SELECT 3", "SELECT 3");
        Expect(DatabaseEngine.SqlServer, SqlServer, "GO 3", null);
        Expect(DatabaseEngine.SqlServer, "SELECT 1\nSELECT 2", "SELECT 2", "SELECT 2");
        Expect(DatabaseEngine.SqlServer, "SELECT 1;\nGO\nSELECT 'incomplete;\nDROP TABLE t", "DROP TABLE", null);

        const string SqliteTrigger = "CREATE TRIGGER tr AFTER INSERT ON t BEGIN INSERT INTO log VALUES ('a;b'); UPDATE t SET i = 3; END;";
        Expect(DatabaseEngine.Sqlite, SqliteTrigger + "\nSELECT 4", "UPDATE", SqliteTrigger);
        Expect(DatabaseEngine.Sqlite, SqliteTrigger + "\nSELECT 4", "SELECT 4", "SELECT 4");
        Expect(DatabaseEngine.Sqlite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT 1; SELECT 2;", "SELECT 2", null);
        Expect(DatabaseEngine.Sqlite, "SELECT ';';\n-- nothing; ", "nothing", null);
        Expect(DatabaseEngine.Sqlite, "SELECT 1;\nSELECT 2 -- inline;", "SELECT 2", "SELECT 2 -- inline;");

        Expect(DatabaseEngine.Mdb, "SELECT * FROM [a;b];\r\n/* comment ; */ SELECT * FROM [logs];", "[logs]",
            "/* comment ; */ SELECT * FROM [logs];");
        Check(DatabaseProviders.Get(DatabaseEngine.Odbc).Dialect.FindCurrentStatement is null &&
            DatabaseProviders.Get(DatabaseEngine.OleDb).Dialect.FindCurrentStatement is null,
            "A generic connection must not infer the dialect for executing a fragment.");
        Console.WriteLine("PASS provider-aware current statements, comments, delimiter boundaries, and compound SQL");

        static void Expect(DatabaseEngine Engine, string Sql, string Marker, string? Expected)
        {
            int Position = Sql.IndexOf(Marker, StringComparison.Ordinal);
            Check(Position >= 0, "The test caret must be inside the fixture.");
            var Range = DatabaseProviders.Get(Engine).Dialect.FindCurrentStatement!(Sql, Position, CancellationToken.None);
            string? Actual = Range is { } Span ? Sql[Span.Start..Span.End] : null;
            Check(Actual == Expected, $"{Engine} at '{Marker}' chose '{Actual ?? "<none>"}' instead of '{Expected ?? "<none>"}'.");
        }
    }
}
