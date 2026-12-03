using System.Windows.Input;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand RunCurrentStatementCommand { get; } =
        new("Run Current Statement", nameof(RunCurrentStatementCommand), typeof(MainWindow));

    private CancellationTokenSource? StatementLookup;

    private void CanRunCurrentStatement(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = CanExecuteInActiveTab && ActiveQuery?.Server?.Provider.Dialect.FindCurrentStatement is not null;

    private async void RunCurrentStatementAsync(object Sender, ExecutedRoutedEventArgs E)
    {
        if (!CanExecuteInActiveTab || ActiveQuery is not { Server: { } Server } Query ||
            Server.Provider.Dialect.FindCurrentStatement is not { } Locate)
        {
            return;
        }

        string Document = Query.Editor.Text;
        long ContextRevision = Query.ExecutionContextRevision;
        int Caret = Query.Editor.CaretIndex;
        using var Request = new CancellationTokenSource();
        StatementLookup?.Cancel();
        StatementLookup = Request;
        SqlTextSpan? Range;
        try
        {
            Range = await Task.Run(() => Locate(Document, Caret, Request.Token), Request.Token);
        }
        catch (OperationCanceledException) when (Request.IsCancellationRequested)
        {
            return;
        }
        catch (InvalidOperationException Exception)
        {
            if (IsCurrent())
            {
                Report(Query, "Cannot identify a statement", Exception.Message + " Select the SQL you want to run and press F5.",
                    ShowMessages: true);
            }
            return;
        }
        finally
        {
            if (ReferenceEquals(StatementLookup, Request))
            {
                StatementLookup = null;
            }
        }

        if (!IsCurrent())
        {
            return;
        }
        if (Range is not { } Statement)
        {
            Report(Query, "No clear statement at the caret",
                "Place the caret inside a statement, or select the SQL you want to run and press F5.", ShowMessages: true);
            return;
        }

        await ExecuteQueryAsync(CurrentStatementArgument: new CurrentStatement(Document, Caret, Statement));

        bool IsCurrent() => !Request.IsCancellationRequested && CanExecuteInActiveTab &&
            ActiveQuery == Query && Query.Server == Server && Query.ExecutionContextRevision == ContextRevision &&
            Query.Editor.Text == Document && Query.Editor.CaretIndex == Caret;
    }

    private sealed record CurrentStatement(string Document, int Caret, SqlTextSpan Range)
    {
        internal bool IsCurrent(SqlQueryEditor Editor) => Editor.Text == Document && Editor.CaretIndex == Caret;
    }
}
