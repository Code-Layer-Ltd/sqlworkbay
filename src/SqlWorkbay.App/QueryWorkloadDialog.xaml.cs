using System.Windows;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class QueryWorkloadDialog : Window
{
    internal QueryWorkloadDialog(WorkloadQuery Query, QueryWorkloadDetail Detail, bool ShowWaits, DiagnosticsPresentation? Labels = null)
    {
        InitializeComponent();
        Title = Labels?.HistoryTitle ?? "Observed Statement Intervals";
        QueryName.Text = Labels?.HistoryQueryLabel?.Invoke(Query) ?? Query.Database ?? "Statement digest";
        WaitTab.Visibility = ShowWaits ? Visibility.Visible : Visibility.Collapsed;
        Statement.Text = Query.Statement;
        RuntimeGrid.ItemsSource = Detail.Intervals;
        WaitCategoryGrid.ItemsSource = Detail.Waits;
        DetailsNote.Text = Detail.Note ?? "";
    }
}
