using System.Diagnostics;

namespace SqlWorkbay.App;

internal sealed class RunningOperation(bool canCancel, bool isQuery = false)
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly CancellationTokenSource _source = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _cancellation;
    private bool _finishing;

    internal CancellationToken Token => _source.Token;
    internal Task Completion => _completion.Task;
    internal bool IsQuery { get; } = isQuery;
    internal TimeSpan Elapsed => Stopwatch.GetElapsedTime(_started);
    internal bool CanCancel => canCancel && !_finishing && _cancellation is null;

    internal void Cancel()
    {
        if (CanCancel)
        {
            _cancellation = _source.CancelAsync();
        }
    }

    internal Task FinishCancellationAsync()
    {
        _finishing = true;
        return _cancellation ?? Task.CompletedTask;
    }

    internal void Complete()
    {
        _source.Dispose();
        _completion.SetResult();
    }
}
