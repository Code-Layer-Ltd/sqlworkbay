using System.Diagnostics;

namespace SqlWorkbay.App;

internal sealed class RunningOperation(bool CanCancelArgument, bool IsQueryArgument = false)
{
    private readonly long Started = Stopwatch.GetTimestamp();
    private readonly CancellationTokenSource Source = new();
    private readonly TaskCompletionSource CompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? Cancellation;
    private bool Finishing;

    internal CancellationToken Token => Source.Token;
    internal Task Completion => CompletionSource.Task;
    internal bool IsQuery { get; } = IsQueryArgument;
    internal TimeSpan Elapsed => Stopwatch.GetElapsedTime(Started);
    internal bool CanCancel => CanCancelArgument && !Finishing && Cancellation is null;

    internal void Cancel()
    {
        if (CanCancel)
        {
            Cancellation = Source.CancelAsync();
        }
    }

    internal Task FinishCancellationAsync()
    {
        Finishing = true;
        return Cancellation ?? Task.CompletedTask;
    }

    internal void Complete()
    {
        Source.Dispose();
        CompletionSource.SetResult();
    }
}
