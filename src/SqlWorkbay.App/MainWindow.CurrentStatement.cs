using System.Windows.Input;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand RunCurrentStatementCommand { get; } =
        new("Run Current Statement", nameof(RunCurrentStatementCommand), typeof(MainWindow));

    private CancellationTokenSource? _statementLookup;

    private void CanRunCurrentStatement(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = CanExecuteInActiveTab && ActiveQuery?.Server?.Provider.Dialect.FindCurrentStatement is not null;

    private async void RunCurrentStatement(object sender, ExecutedRoutedEventArgs e)
    {
        if (!CanExecuteInActiveTab || ActiveQuery is not { Server: { } server } query ||
            server.Provider.Dialect.FindCurrentStatement is not { } locate)
        {
            return;
        }

        string document = query.Editor.Text;
        int caret = query.Editor.CaretIndex;
        using var request = new CancellationTokenSource();
        _statementLookup?.Cancel();
        _statementLookup = request;
        SqlTextSpan? range;
        try
        {
            range = await Task.Run(() => locate(document, caret, request.Token), request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return;
        }
        catch (InvalidOperationException exception)
        {
            if (IsCurrent())
            {
                Report(query, "Cannot identify a statement", exception.Message + " Select the SQL you want to run and press F5.",
                    showMessages: true);
            }
            return;
        }
        finally
        {
            if (ReferenceEquals(_statementLookup, request))
            {
                _statementLookup = null;
            }
        }

        if (!IsCurrent())
        {
            return;
        }
        if (range is not { } statement)
        {
            Report(query, "No clear statement at the caret",
                "Place the caret inside a statement, or select the SQL you want to run and press F5.", showMessages: true);
            return;
        }

        await ExecuteQueryAsync(currentStatement: new CurrentStatement(document, caret, statement));

        bool IsCurrent() => !request.IsCancellationRequested && CanExecuteInActiveTab &&
            ActiveQuery == query && query.Server == server && query.Editor.Text == document && query.Editor.CaretIndex == caret;
    }

    private sealed record CurrentStatement(string Document, int Caret, SqlTextSpan Range)
    {
        internal bool IsCurrent(SqlQueryEditor editor) => editor.Text == Document && editor.CaretIndex == Caret;
    }
}
