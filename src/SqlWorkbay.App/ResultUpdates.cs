using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.App;

internal static class ResultUpdates
{
    internal static int CountRows(IReadOnlyCollection<ResultEditChange> changes) => changes.FirstOrDefault()?.Edit switch
    {
        MySqlResultEdit => MySqlResultEdit.CountRows(changes.Select(ToMySql)),
        SqlServerResultEdit => SqlServerResultEdit.CountRows(changes),
        _ => 0
    };

    internal static IReadOnlyList<IResultUpdate> Build(IEnumerable<ResultEditChange> changes, DatabaseEngine engine) =>
        engine == DatabaseEngine.SqlServer
            ? SqlServerResultEdit.BuildUpdates(changes)
            : MySqlResultEdit.BuildUpdates(changes.Select(ToMySql)).Select(update => new MySqlUpdate(update)).ToArray();

    internal static string Script(IEnumerable<IResultUpdate> updates, DatabaseEngine engine) =>
        string.Join(engine == DatabaseEngine.SqlServer ? "\r\nGO\r\n\r\n" : "\r\n\r\n", updates.Select(update => update.Sql));

    private static MySqlResultChange ToMySql(ResultEditChange change) => new((MySqlResultEdit)change.Edit, change.Value);

    internal sealed class MySqlUpdate(MySqlResultUpdate update) : IResultUpdate
    {
        internal MySqlResultUpdate Update => update;
        public string Sql => update.Sql;
        public IReadOnlyList<ResultEditChange> Changes { get; } = update.Changes
            .Select(change => new ResultEditChange(change.Edit, change.Value)).ToArray();
    }
}
