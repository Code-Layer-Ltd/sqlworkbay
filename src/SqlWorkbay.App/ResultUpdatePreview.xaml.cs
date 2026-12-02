using System.Windows;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class ResultUpdatePreview : Window
{
    internal ResultUpdatePreview(IReadOnlyList<IResultUpdate> Updates, DatabaseEngine Engine, bool CanExecute)
    {
        InitializeComponent();
        UpdateSummary.Text = $"{Updates.Count:N0} {(Updates.Count == 1 ? "row" : "rows")} to update";
        ProposedSql.Text = ResultUpdates.Script(Updates, Engine);
        ExecuteUpdatesButton.IsEnabled = CanExecute;
        ExecutionNote.Text = !CanExecute ? "Rerun the original query to apply edits. You can copy the SQL from this preview." :
            Updates.Count > 1 ? "Updates run in order on the current session. If a later row fails, earlier updates stay applied." :
            "The update runs on the current query session.";
    }

    private void ConfirmUpdates(object Sender, RoutedEventArgs E) => DialogResult = true;
}
