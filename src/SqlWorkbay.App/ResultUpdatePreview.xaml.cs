using System.Windows;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class ResultUpdatePreview : Window
{
    internal ResultUpdatePreview(IReadOnlyList<IResultUpdate> Updates, string Script, bool CanExecute)
    {
        InitializeComponent();
        UpdateSummary.Text = $"{Updates.Count:N0} {(Updates.Count == 1 ? "row" : "rows")} to update";
        ProposedSql.Text = Script;
        ExecuteUpdatesButton.IsEnabled = CanExecute;
        ExecutionNote.Text = !CanExecute ? "Rerun the original query to apply edits. You can copy the SQL from this preview." :
            Updates.Count > 1 ? "Updates run in order on the current session. If a later row fails, earlier updates stay applied." :
            "The update runs on the current query session.";
    }

    internal ResultUpdatePreview(string Action, string Script)
    {
        InitializeComponent();
        Title = "Preview " + Action;
        UpdateSummary.Text = Action;
        ProposedSql.Text = Script;
        ExecuteUpdatesButton.Content = "_Apply";
        ExecutionNote.Text = "The change uses the current query session. Rerun the query afterward to see the updated results.";
    }

    private void ConfirmUpdates(object Sender, RoutedEventArgs E) => DialogResult = true;
}
