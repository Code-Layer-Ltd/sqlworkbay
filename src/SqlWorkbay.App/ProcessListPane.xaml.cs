using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class ProcessListPane : UserControl
{
    private readonly WorkbayServer Catalog;
    private ProcessSnapshot Snapshot = new([]);
    private RunningOperation? Refresh;
    private DateTimeOffset? SampleTime;
    private bool Closed;

    internal ProcessListPane(WorkbayServer CatalogArgument)
    {
        Catalog = CatalogArgument;
        InitializeComponent();
        if (CatalogArgument.Engine == DatabaseEngine.SqlServer)
        {
            RequestColumn.Visibility = BlockerColumn.Visibility = Visibility.Visible;
        }
        AutoRefresh.RefreshRequested += () => RefreshAsync(Automatic: true);
    }

    private async void OnLoadedAsync(object Sender, RoutedEventArgs E)
    {
        if (SampleTime is null)
        {
            await RefreshAsync();
        }
    }

    private async void RefreshProcessesAsync(object Sender, RoutedEventArgs E) => await RefreshAsync();

    private void ChangeProcessFilter(object Sender, RoutedEventArgs E)
    {
        if (Refresh is null && SampleTime is not null)
        {
            ShowSnapshot();
        }
    }

    private async Task RefreshAsync(bool Automatic = false)
    {
        if (Refresh is not null || Closed || (Automatic && (!IsLoaded || !AutoRefresh.IsEnabledByUser)))
        {
            return;
        }

        var RefreshValue = new RunningOperation(CanCancelArgument: true);
        Refresh = RefreshValue;
        AutoRefresh.SetRefreshing(true);
        RefreshProcessesButton.IsEnabled = false;
        IncludeIdle.IsEnabled = false;
        if (!Automatic || SampleTime is null)
        {
            ProcessStatus.Text = "Loading processes…";
        }
        try
        {
            Snapshot = await Catalog.ListProcessesAsync(RefreshValue.Token);
            SampleTime = DateTimeOffset.Now;
            if (!Closed)
            {
                ShowSnapshot();
            }
        }
        catch (Exception Error)
        {
            if (!Closed)
            {
                string SnapshotValue = SampleTime is { } Time ? $" Showing the snapshot from {Time:T}." : "";
                ProcessStatus.Text = $"Could not load processes. {Error.Message}{SnapshotValue}";
            }
        }
        finally
        {
            try
            {
                await RefreshValue.FinishCancellationAsync();
            }
            catch (AggregateException)
            {
                // A closed window has no UI to update.
            }

            Refresh = null;
            RefreshValue.Complete();
            if (!Closed)
            {
                RefreshProcessesButton.IsEnabled = true;
                IncludeIdle.IsEnabled = true;
                AutoRefresh.SetRefreshing(false);
            }
        }
    }

    private void ShowSnapshot()
    {
        var Visible = IncludeIdle.IsChecked == true ? Snapshot.Processes :
            Snapshot.Processes.Where(Process => !Process.Command.Equals("Sleep", StringComparison.OrdinalIgnoreCase) &&
                !Process.Command.Equals("Idle", StringComparison.OrdinalIgnoreCase)).ToArray();
        var Selected = ProcessesGrid.SelectedItem as ServerProcess;
        ProcessesGrid.ItemsSource = Visible;
        ProcessesGrid.SelectedItem = Visible.FirstOrDefault(Process => Process.Id == Selected?.Id && Process.RequestId == Selected.RequestId);
        ProcessStatus.Text = Snapshot.Visibility ?? $"{Visible.Count:N0} visible processes · Updated {SampleTime:T}";
    }

    internal async Task CloseAsync()
    {
        Closed = true;
        AutoRefresh.Stop();
        if (Refresh is { } RefreshValue)
        {
            RefreshValue.Cancel();
            await RefreshValue.Completion;
        }
    }
}
