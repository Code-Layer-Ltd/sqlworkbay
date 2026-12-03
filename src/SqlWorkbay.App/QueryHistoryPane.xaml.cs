using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class QueryHistoryPane : UserControl
{
    private readonly QueryHistory History;

    internal QueryHistoryPane(QueryHistory HistoryArgument)
    {
        History = HistoryArgument;
        InitializeComponent();
        Loaded += OnLoadedAsync;
        Unloaded += (_, _) => History.Changed -= UpdateHistory;
        UpdateHistory();
    }

    internal event Action<QueryHistoryEntry>? OpenRequested;

    private async void OnLoadedAsync(object Sender, RoutedEventArgs E)
    {
        History.Changed += UpdateHistory;
        UpdateHistory();
        await History.RefreshAsync();
    }

    private void FilterHistory(object Sender, TextChangedEventArgs E)
    {
        if (IsInitialized)
        {
            UpdateHistory();
        }
    }

    private void UpdateHistory()
    {
        string Filter = SearchInput.Text.Trim();
        var Matches = History.Entries.Where(Entry => Entry.Sql.Contains(Filter, StringComparison.OrdinalIgnoreCase) ||
            Entry.EngineName.Contains(Filter, StringComparison.OrdinalIgnoreCase) ||
            Entry.DisplayServer.Contains(Filter, StringComparison.OrdinalIgnoreCase) ||
            Entry.Database?.Contains(Filter, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        var Selected = HistoryGrid.SelectedItem as QueryHistoryEntry;
        HistoryGrid.ItemsSource = Matches;
        HistoryGrid.SelectedItem = Selected is not null && Matches.Contains(Selected) ? Selected : Matches.FirstOrDefault();
        UpdateSelection();
        HistoryStatus.Text = History.Error ?? (Matches.Length == 0 ? "No matching queries." : "");
        ClearButton.IsEnabled = History.Entries.Count > 0 || History.Error is not null;
    }

    private void SelectionChanged(object Sender, SelectionChangedEventArgs E)
    {
        if (IsInitialized)
        {
            UpdateSelection();
        }
    }

    private void UpdateSelection()
    {
        var Entry = HistoryGrid.SelectedItem as QueryHistoryEntry;
        SqlPreview.Text = Entry?.Sql ?? "";
        OpenButton.IsEnabled = Entry is not null;
    }

    private void ClearHistory(object Sender, RoutedEventArgs E)
    {
        if (MessageBox.Show(Window.GetWindow(this), "Clear the saved query history on this computer?", "Query History",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
        {
            History.Clear();
        }
    }

    private void OpenQuery(object Sender, RoutedEventArgs E)
    {
        if (HistoryGrid.SelectedItem is QueryHistoryEntry Entry)
        {
            OpenRequested?.Invoke(Entry);
        }
    }

    private void OpenRow(object Sender, MouseButtonEventArgs E)
    {
        if (E.ChangedButton == MouseButton.Left && Sender is DataGridRow { Item: QueryHistoryEntry Entry })
        {
            E.Handled = true;
            OpenRequested?.Invoke(Entry);
        }
    }
}
