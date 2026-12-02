using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal sealed record ResultEditingOptions(
    Func<IEnumerable<ResultEditChange>, int> CountRows,
    Func<IEnumerable<ResultEditChange>, IReadOnlyList<IResultUpdate>> Build,
    string StatementSeparator)
{
    internal string Script(IEnumerable<IResultUpdate> Updates) =>
        string.Join(StatementSeparator, Updates.Select(Update => Update.Sql));
}
