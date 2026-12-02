using System.Windows.Controls;
using System.Windows.Input;
using SqlWorkbay.App;
using SqlWorkbay.Core;

namespace SqlWorkbay.SmokeTests;

internal static partial class Program
{
    private static void CheckEditorFormatting()
    {
        const string multiItemQuery = "SELECT T1.A, T1.B FROM T1 INNER JOIN T2 ON T2.Key = T1.Key AND T2.Key2 = T1.Key2 WHERE T1.A1 = 1 AND T1.A2 = 2";
        const string multiItemLayout = "SELECT\r\n\tT1.A,\r\n\tT1.B\r\nFROM T1\r\nINNER JOIN T2 ON\r\n\tT2.Key = T1.Key\r\n\tAND T2.Key2 = T1.Key2\r\nWHERE\r\n\tT1.A1 = 1\r\n\tAND T1.A2 = 2";
        CheckFormat(DatabaseEngine.MySql, multiItemQuery, multiItemLayout);
        CheckFormat(DatabaseEngine.SqlServer, multiItemQuery, multiItemLayout);
        CheckFormat(DatabaseEngine.MySql,
            "SELECT T1.A\r\n, T1.B FROM T1 INNER JOIN T2\r\nON T2.Key = T1.Key AND T2.Key2 = T1.Key2 WHERE T1.A1 = 1 AND T1.A2 = 2",
            multiItemLayout);
        CheckFormat(DatabaseEngine.MySql,
            "SELECT\r\n\tT1.A\r\nFROM T1 INNER JOIN T2 ON\r\n\tT2.Key = T1.Key WHERE\r\n\tT1.A1 = 1",
            "SELECT T1.A\r\nFROM T1\r\nINNER JOIN T2 ON T2.Key = T1.Key\r\nWHERE T1.A1 = 1");
        CheckFormat(DatabaseEngine.MySql,
            "select concat(a,b) from t where (a=1 or b=2) and\r\n c between 3 and 4 or\r\n d=5;",
            "SELECT concat(a, b)\r\nFROM t\r\nWHERE\r\n\t(a = 1 OR b = 2)\r\n\tAND c BETWEEN 3 AND 4\r\n\tOR d = 5;");
        CheckFormat(DatabaseEngine.MySql,
            "select t.a from t join u on t.a=u.a and t.b=u.b left join v on t.a=v.a where t.a=1;",
            "SELECT t.a\r\nFROM t\r\nJOIN u ON\r\n\tt.a = u.a\r\n\tAND t.b = u.b\r\nLEFT JOIN v ON t.a = v.a\r\nWHERE t.a = 1;");
        CheckFormat(DatabaseEngine.MySql,
            "select case when end=1 and b=2 then c else d end from t where id between 1 and 2;",
            "SELECT CASE WHEN end = 1 AND b = 2 THEN c ELSE d end\r\nFROM t\r\nWHERE id BETWEEN 1 AND 2;");
        CheckFormat(DatabaseEngine.SqlServer, "SELECT TOP (10) WITH TIES a,b FROM dbo.t ORDER BY a;",
            "SELECT TOP (10) WITH TIES\r\n\ta,\r\n\tb\r\nFROM dbo.t\r\nORDER BY a;");
        CheckFormat(DatabaseEngine.PostgreSql, "select distinct on (a,b) array[1,2],a,b from t;",
            "SELECT DISTINCT ON (a, b)\r\n\tarray[1, 2],\r\n\ta,\r\n\tb\r\nFROM t;");
        CheckFormat(DatabaseEngine.MySql, "select (select id from t where a=1 and b=2),name from u;",
            "SELECT\r\n\t(\r\n\t\tSELECT id\r\n\t\tFROM t\r\n\t\tWHERE\r\n\t\t\ta = 1\r\n\t\t\tAND b = 2\r\n\t),\r\n\tname\r\nFROM u;");
        CheckFormat(DatabaseEngine.MySql,
            "with q as (select id,`from` from Items where id>=2) select q.from,count(*) from q left join Data d on q.id=d.id;",
            "WITH q AS (\r\n\tSELECT\r\n\t\tid,\r\n\t\t`from`\r\n\tFROM Items\r\n\tWHERE id >= 2\r\n)\r\nSELECT\r\n\tq.from,\r\n\tcount(*)\r\nFROM q\r\nLEFT JOIN Data d ON q.id = d.id;");
        CheckFormat(DatabaseEngine.MySql,
            "select end,offset,_utf8mb4'where',@`Var` from Mixed; -- keep this\nselect 2;",
            "SELECT\n\tend,\n\toffset,\n\t_utf8mb4'where',\n\t@`Var`\nFROM Mixed; -- keep this\nSELECT 2;");
        CheckFormat(DatabaseEngine.MySql, "select 'C:\\Temp',Files.delimiter from Files;",
            "SELECT\r\n\t'C:\\Temp',\r\n\tFiles.delimiter\r\nFROM Files;");
        CheckFormat(DatabaseEngine.SqlServer,
            "select N'go 2',[where] from [Order] where id<>3;\r\nGO 2\r\nselect 1;",
            "SELECT\r\n\tN'go 2',\r\n\t[where]\r\nFROM [Order]\r\nWHERE id <> 3;\r\nGO 2\r\nSELECT 1;");
        CheckFormat(DatabaseEngine.PostgreSql,
            "select $$from; -- where$$::text,'a'\n'b' from \"Table\" where value is distinct from $1;",
            "SELECT\n\t$$from; -- where$$::text,\n\t'a'\n'b'\nFROM \"Table\"\nWHERE value IS DISTINCT FROM $1;");
        CheckFormat(DatabaseEngine.Sqlite,
            "select `select`,x'ff',$p::scope(=,) from [Order] where id=?1;",
            "SELECT\r\n\t`select`,\r\n\tx'ff',\r\n\t$p::scope(=,)\r\nFROM [Order]\r\nWHERE id = ?1;");
        CheckFormat(DatabaseEngine.Mdb, "select top 1 [Order Date] from [Order] where [Order Date]>=#2026-01-02#;",
            "SELECT TOP 1 [Order Date]\r\nFROM [Order]\r\nWHERE [Order Date] >= #2026-01-02#;");

        const string script = "select 1;\r\nselect id from Items;\r\nselect 3;";
        int start = script.IndexOf("select id", StringComparison.Ordinal);
        const string statement = "select id from Items;";
        var partial = SqlQueryFormatter.Format(script, DatabaseEngine.MySql, start, statement.Length);
        Check(partial?.Text == "select 1;\r\nSELECT id\r\nFROM Items;\r\nselect 3;" &&
            SqlQueryFormatter.Format(script, DatabaseEngine.MySql, start + 1, statement.Length - 1) is null,
            "Formatting must stay within the selection and preserve partially selected tokens.");
        Check(SqlQueryFormatter.Format("select 'unfinished", DatabaseEngine.MySql, 0, 0) is null &&
            SqlQueryFormatter.Format("select 'it\\'s ambiguous';", DatabaseEngine.MySql, 0, 0) is null &&
            SqlQueryFormatter.Format("delimiter $$\nselect 1$$", DatabaseEngine.MySql, 0, 0) is null &&
            SqlQueryFormatter.Format("select id, delimiter from Files;", DatabaseEngine.MySql, 0, 0) is null &&
            SqlQueryFormatter.Format("copy data from stdin;\nselect 1\n\\.", DatabaseEngine.PostgreSql, 0, 0) is null,
            "Formatting must preserve incomplete literals, custom delimiters, and PostgreSQL copy data.");
        Console.WriteLine("PASS query formatting across dialects, token preservation, and selection boundaries");

        static void CheckFormat(DatabaseEngine engine, string original, string expected)
        {
            var result = SqlQueryFormatter.Format(original, engine, 0, 0);
            Check(result?.Text == expected, $"Unexpected {engine} formatting: {result?.Text ?? "<unchanged>"}");
            Check(SqlQueryFormatter.Format(expected, engine, 0, 0) is null, $"{engine} formatting must be idempotent.");
        }
    }
}

internal static partial class WindowChecks
{
    private static void CheckEditorFormattingCommand(MainWindow window, QueryPane query)
    {
        var editor = query.Editor;
        string original = editor.Text;
        int originalStart = editor.SelectionStart;
        int originalLength = editor.SelectionLength;
        try
        {
            var command = MainWindow.FormatSqlCommand;
            var editMenu = Find<Menu>(window, "MenuBar").Items.OfType<MenuItem>().Single(item => Equals(item.Header, "_Edit"));
            Program.Check(editMenu.Items.OfType<MenuItem>().Any(item => item.Command == command && item.InputGestureText == "Alt+Shift+F") &&
                window.InputBindings.OfType<KeyBinding>().Any(binding => binding.Key == Key.F &&
                    binding.Modifiers == (ModifierKeys.Alt | ModifierKeys.Shift) && binding.Command == command),
                "Format SQL must be available from Edit and Alt+Shift+F.");

            const string sample = "select a,b from t;";
            const string formatted = "SELECT\r\n\ta,\r\n\tb\r\nFROM t;";
            editor.Text = sample;
            editor.CaretIndex = sample.IndexOf('b');
            command.Execute(null, window);
            Program.Check(editor.Text == formatted && editor.CaretIndex == formatted.IndexOf('b') &&
                query.HasUnsavedSql, "Formatting the active document must keep the caret at the same token and mark the draft as edited.");
            command.Execute(null, window);
            Program.Check(editor.Undo() && editor.Text == sample, "Formatting, including a repeated command, must undo in one step.");

            editor.Text = "select 0;\r\n" + sample + "\r\nselect 1;";
            editor.Select("select 0;\r\n".Length, sample.Length);
            command.Execute(null, window);
            Program.Check(editor.Text == "select 0;\r\n" + formatted + "\r\nselect 1;" && editor.SelectedText == formatted,
                "Formatting selected SQL must leave the rest of the tab untouched and retain the selection.");
            editor.IsReadOnly = true;
            Program.Check(!command.CanExecute(null, window), "Formatting must be disabled in a read-only editor.");
        }
        finally
        {
            editor.IsReadOnly = false;
            editor.Text = original;
            editor.Select(originalStart, originalLength);
        }
        Console.WriteLine("PASS query editor formatting command, caret, selection, and undo");
    }
}
