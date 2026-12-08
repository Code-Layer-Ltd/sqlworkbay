namespace SqlWorkbay.Core;

public interface IResultEdit
{
    ResultColumnOrigin Target { get; }
    string? OriginalValue { get; }
    bool AllowsNull { get; }
    bool AllowsLineBreaks => false;
}

public sealed record ResultEditChange(IResultEdit Edit, string? Value);

public interface IResultUpdate
{
    string Sql { get; }
    IReadOnlyList<ResultEditChange> Changes { get; }
    bool RequiresReadBack => false;
    ResultColumnOrigin? ConcurrencyColumn => null;
}

public class ResultUpdateOutcomeException(string Message, Exception Cause) : Exception(Message, Cause);
