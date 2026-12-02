using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class QueryProfilerPane : UserControl
{
    private readonly WorkbayServer _server;
    private readonly Func<ProfileMode, string?, CancellationToken, Task<ProfileSnapshot>> _read;
    private RunningOperation? _refresh;
    private bool _loadedSnapshot;
    private bool _closed;

    internal QueryProfilerPane(WorkbayServer server)
    {
        _server = server;
        _read = server.CreateProfiler();
        InitializeComponent();
        DatabasePicker.ItemsSource = server.DatabaseNodes.Keys.ToArray();
        DatabasePicker.SelectedItem = server.Database;
        if (server.Engine == DatabaseEngine.SqlServer)
        {
            CpuColumn.Visibility = ReadsColumn.Visibility = Visibility.Visible;
            ExaminedColumn.Visibility = Visibility.Collapsed;
            ThreadColumn.Header = "Session";
        }
        AutoRefresh.RefreshRequested += RefreshAsync;
        UpdateColumns();
    }

    internal event Action<ProfileRow>? OpenRequested;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_loadedSnapshot)
        {
            await RefreshAsync();
        }
    }

    private void OpenStatement(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && sender is DataGridRow { Item: ProfileRow row })
        {
            e.Handled = true;
            OpenRequested?.Invoke(row);
        }
    }

    private async void ChangeMode(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
        {
            ProfileGrid.ItemsSource = null;
            UpdateColumns();
            await RefreshAsync();
        }
    }

    private void UpdateColumns()
    {
        bool top = ModePicker.SelectedIndex == 1;
        ThreadColumn.Visibility = top ? Visibility.Collapsed : Visibility.Visible;
        ExecutionsColumn.Visibility = AverageColumn.Visibility = top ? Visibility.Visible : Visibility.Collapsed;
        DurationColumn.Header = top ? "Total (ms)" : "Duration (ms)";
        DatabasePicker.Visibility = top && _server.Engine == DatabaseEngine.SqlServer ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RefreshFromButton(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_closed || _refresh is not null || !IsLoaded)
        {
            return;
        }

        var operation = new RunningOperation(canCancel: true);
        _refresh = operation;
        AutoRefresh.SetRefreshing(true);
        RefreshButton.IsEnabled = ModePicker.IsEnabled = DatabasePicker.IsEnabled = false;
        if (ProfileGrid.Items.Count == 0)
        {
            ProfilerStatus.Text = "Reading statement statistics…";
        }
        try
        {
            var mode = ModePicker.SelectedIndex == 1 ? ProfileMode.TopStatements : ProfileMode.RecentStatements;
            var snapshot = await _read(mode, (string?)DatabasePicker.SelectedItem, operation.Token);
            if (!_closed)
            {
                _loadedSnapshot = true;
                string? selected = (ProfileGrid.SelectedItem as ProfileRow)?.Key;
                ProfileGrid.ItemsSource = snapshot.Rows;
                ProfileGrid.SelectedItem = snapshot.Rows.FirstOrDefault(row => row.Key == selected);
                ProfilerStatus.Text = snapshot.UnavailableReason ??
                    $"{snapshot.Rows.Count:N0} statements · {snapshot.Source} · {DateTime.Now:T}";
                if (snapshot.UnavailableReason is not null)
                {
                    AutoRefresh.DisableAutoRefresh();
                }
            }
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!_closed)
            {
                AutoRefresh.DisableAutoRefresh();
                ProfilerStatus.Text = $"Could not load the profiler. {exception.Message}";
            }
        }
        finally
        {
            try
            {
                await operation.FinishCancellationAsync();
            }
            catch (AggregateException)
            {
                // Closing the tab releases the profiler operation even if cancellation reported an error.
            }
            _refresh = null;
            RefreshButton.IsEnabled = ModePicker.IsEnabled = DatabasePicker.IsEnabled = !_closed;
            AutoRefresh.SetRefreshing(false);
            operation.Complete();
        }
    }

    internal async Task CloseAsync()
    {
        _closed = true;
        AutoRefresh.Stop();
        if (_refresh is { } refresh)
        {
            refresh.Cancel();
            await refresh.Completion;
        }
    }
}
