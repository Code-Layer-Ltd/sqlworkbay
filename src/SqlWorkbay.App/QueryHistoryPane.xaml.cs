using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class QueryHistoryPane : UserControl
{
    private readonly QueryHistory _history;

    internal QueryHistoryPane(QueryHistory history)
    {
        _history = history;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _history.Changed += UpdateHistory;
            UpdateHistory();
        };
        Unloaded += (_, _) => _history.Changed -= UpdateHistory;
        UpdateHistory();
    }

    internal event Action<QueryHistoryEntry>? OpenRequested;

    private void FilterHistory(object sender, TextChangedEventArgs e)
    {
        if (IsInitialized)
        {
            UpdateHistory();
        }
    }

    private void UpdateHistory()
    {
        string filter = SearchInput.Text.Trim();
        var matches = _history.Entries.Where(entry => entry.Sql.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            entry.EngineName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            entry.DisplayServer.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            entry.Database?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        var selected = HistoryGrid.SelectedItem as QueryHistoryEntry;
        HistoryGrid.ItemsSource = matches;
        HistoryGrid.SelectedItem = selected is not null && matches.Contains(selected) ? selected : matches.FirstOrDefault();
        UpdateSelection();
        HistoryStatus.Text = _history.Error ?? (matches.Length == 0 ? "No matching queries." : "");
        ClearButton.IsEnabled = _history.Entries.Count > 0 || _history.Error is not null;
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsInitialized)
        {
            UpdateSelection();
        }
    }

    private void UpdateSelection()
    {
        var entry = HistoryGrid.SelectedItem as QueryHistoryEntry;
        SqlPreview.Text = entry?.Sql ?? "";
        OpenButton.IsEnabled = entry is not null;
    }

    private void ClearHistory(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this), "Clear the saved query history on this computer?", "Query History",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
        {
            _history.Clear();
        }
    }

    private void OpenQuery(object sender, RoutedEventArgs e)
    {
        if (HistoryGrid.SelectedItem is QueryHistoryEntry entry)
        {
            OpenRequested?.Invoke(entry);
        }
    }

    private void OpenRow(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && sender is DataGridRow { Item: QueryHistoryEntry entry })
        {
            e.Handled = true;
            OpenRequested?.Invoke(entry);
        }
    }
}
