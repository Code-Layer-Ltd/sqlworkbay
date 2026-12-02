using System.Windows;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class ResultUpdatePreview : Window
{
    internal ResultUpdatePreview(IReadOnlyList<IResultUpdate> updates, DatabaseEngine engine, bool canExecute)
    {
        InitializeComponent();
        UpdateSummary.Text = $"{updates.Count:N0} {(updates.Count == 1 ? "row" : "rows")} to update";
        ProposedSql.Text = ResultUpdates.Script(updates, engine);
        ExecuteUpdatesButton.IsEnabled = canExecute;
        ExecutionNote.Text = !canExecute ? "Rerun the original query to apply edits. You can copy the SQL from this preview." :
            updates.Count > 1 ? "Updates run in order on the current session. If a later row fails, earlier updates stay applied." :
            "The update runs on the current query session.";
    }

    private void ConfirmUpdates(object sender, RoutedEventArgs e) => DialogResult = true;
}
