using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.MySql;

internal static class MySqlResultUpdates
{
    internal static ResultEditingOptions Options { get; } = new(
        Changes => MySqlResultEdit.CountRows(Changes.Select(ToMySql)),
        Changes => MySqlResultEdit.BuildUpdates(Changes.Select(ToMySql)).Select(Update => new MySqlUpdate(Update)).ToArray(),
        "\r\n\r\n");

    private static MySqlResultChange ToMySql(ResultEditChange Change) => new((MySqlResultEdit)Change.Edit, Change.Value);

    internal sealed class MySqlUpdate(MySqlResultUpdate UpdateArgument) : IResultUpdate
    {
        internal MySqlResultUpdate Update => UpdateArgument;
        public string Sql => UpdateArgument.Sql;
        public IReadOnlyList<ResultEditChange> Changes { get; } = UpdateArgument.Changes
            .Select(Change => new ResultEditChange(Change.Edit, Change.Value)).ToArray();
    }
}
