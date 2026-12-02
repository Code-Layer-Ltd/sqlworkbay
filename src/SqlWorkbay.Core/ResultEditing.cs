namespace SqlWorkbay.Core;

public interface IResultEdit
{
    ResultColumnOrigin Target { get; }
    string? OriginalValue { get; }
    bool AllowsNull { get; }
}

public sealed record ResultEditChange(IResultEdit Edit, string? Value);

public interface IResultUpdate
{
    string Sql { get; }
    IReadOnlyList<ResultEditChange> Changes { get; }
}
