using System.Windows;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class QueryWorkloadDialog : Window
{
    internal QueryWorkloadDialog(WorkloadQuery query, QueryWorkloadDetail detail, bool showWaits)
    {
        InitializeComponent();
        Title = showWaits ? "Query Store History" : "Observed Statement Intervals";
        QueryName.Text = showWaits ? $"{query.Database} · Query {query.Key}" : query.Database ?? "Statement digest";
        WaitTab.Visibility = showWaits ? Visibility.Visible : Visibility.Collapsed;
        Statement.Text = query.Statement;
        RuntimeGrid.ItemsSource = detail.Intervals;
        WaitCategoryGrid.ItemsSource = detail.Waits;
        DetailsNote.Text = detail.Note ?? "";
    }
}
