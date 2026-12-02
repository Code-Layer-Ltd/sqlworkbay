using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class ProcessListPane : UserControl
{
    private readonly WorkbayServer _catalog;
    private ProcessSnapshot _snapshot = new([]);
    private RunningOperation? _refresh;
    private DateTimeOffset? _sampleTime;
    private bool _closed;

    internal ProcessListPane(WorkbayServer catalog)
    {
        _catalog = catalog;
        InitializeComponent();
        if (catalog.Engine == DatabaseEngine.SqlServer)
        {
            RequestColumn.Visibility = BlockerColumn.Visibility = Visibility.Visible;
        }
        AutoRefresh.RefreshRequested += () => RefreshAsync(automatic: true);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_sampleTime is null)
        {
            await RefreshAsync();
        }
    }

    private async void RefreshProcesses(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void ChangeProcessFilter(object sender, RoutedEventArgs e)
    {
        if (_refresh is null && _sampleTime is not null)
        {
            ShowSnapshot();
        }
    }

    private async Task RefreshAsync(bool automatic = false)
    {
        if (_refresh is not null || _closed || (automatic && (!IsLoaded || !AutoRefresh.IsEnabledByUser)))
        {
            return;
        }

        var refresh = new RunningOperation(canCancel: true);
        _refresh = refresh;
        AutoRefresh.SetRefreshing(true);
        RefreshProcessesButton.IsEnabled = false;
        IncludeIdle.IsEnabled = false;
        if (!automatic || _sampleTime is null)
        {
            ProcessStatus.Text = "Loading processes…";
        }
        try
        {
            _snapshot = await _catalog.ListProcessesAsync(refresh.Token);
            _sampleTime = DateTimeOffset.Now;
            if (!_closed)
            {
                ShowSnapshot();
            }
        }
        catch (Exception exception)
        {
            if (!_closed)
            {
                string snapshot = _sampleTime is { } time ? $" Showing the snapshot from {time:T}." : "";
                ProcessStatus.Text = $"Could not load processes. {exception.Message}{snapshot}";
            }
        }
        finally
        {
            try
            {
                await refresh.FinishCancellationAsync();
            }
            catch (AggregateException)
            {
                // A closed window has no UI to update.
            }

            _refresh = null;
            refresh.Complete();
            if (!_closed)
            {
                RefreshProcessesButton.IsEnabled = true;
                IncludeIdle.IsEnabled = true;
                AutoRefresh.SetRefreshing(false);
            }
        }
    }

    private void ShowSnapshot()
    {
        var visible = IncludeIdle.IsChecked == true ? _snapshot.Processes :
            _snapshot.Processes.Where(process => !process.Command.Equals("Sleep", StringComparison.OrdinalIgnoreCase) &&
                !process.Command.Equals("Idle", StringComparison.OrdinalIgnoreCase)).ToArray();
        var selected = ProcessesGrid.SelectedItem as ServerProcess;
        ProcessesGrid.ItemsSource = visible;
        ProcessesGrid.SelectedItem = visible.FirstOrDefault(process => process.Id == selected?.Id && process.RequestId == selected.RequestId);
        ProcessStatus.Text = _snapshot.Visibility ?? $"{visible.Count:N0} visible processes · Updated {_sampleTime:T}";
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
