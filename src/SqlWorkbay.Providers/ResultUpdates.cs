using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.Providers;

internal static class ResultUpdates
{
    internal static int CountRows(IReadOnlyCollection<ResultEditChange> Changes) => Changes.FirstOrDefault()?.Edit switch
    {
        MySqlResultEdit => MySqlResultEdit.CountRows(Changes.Select(ToMySql)),
        SqlServerResultEdit => SqlServerResultEdit.CountRows(Changes),
        _ => 0
    };

    internal static IReadOnlyList<IResultUpdate> Build(IEnumerable<ResultEditChange> Changes, DatabaseEngine Engine) =>
        Engine == DatabaseEngine.SqlServer
            ? SqlServerResultEdit.BuildUpdates(Changes)
            : MySqlResultEdit.BuildUpdates(Changes.Select(ToMySql)).Select(Update => new MySqlUpdate(Update)).ToArray();

    internal static string Script(IEnumerable<IResultUpdate> Updates, DatabaseEngine Engine) =>
        string.Join(Engine == DatabaseEngine.SqlServer ? "\r\nGO\r\n\r\n" : "\r\n\r\n", Updates.Select(Update => Update.Sql));

    private static MySqlResultChange ToMySql(ResultEditChange Change) => new((MySqlResultEdit)Change.Edit, Change.Value);

    internal sealed class MySqlUpdate(MySqlResultUpdate UpdateArgument) : IResultUpdate
    {
        internal MySqlResultUpdate Update => UpdateArgument;
        public string Sql => UpdateArgument.Sql;
        public IReadOnlyList<ResultEditChange> Changes { get; } = UpdateArgument.Changes
            .Select(Change => new ResultEditChange(Change.Edit, Change.Value)).ToArray();
    }
}
