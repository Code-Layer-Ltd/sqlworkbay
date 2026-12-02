using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class QueryProfilerPane : UserControl
{
    private readonly WorkbayServer Server;
    private readonly Func<ProfileMode, string?, CancellationToken, Task<ProfileSnapshot>> Read;
    private RunningOperation? Refresh;
    private bool LoadedSnapshot;
    private bool Closed;

    internal QueryProfilerPane(WorkbayServer TargetServer)
    {
        Server = TargetServer;
        Read = TargetServer.Connection.CreateProfiler();
        InitializeComponent();
        DatabasePicker.ItemsSource = TargetServer.DatabaseNodes.Keys.ToArray();
        DatabasePicker.SelectedItem = TargetServer.Database;
        if (TargetServer.Supports(DatabaseFeatures.ProfilerResourceMetrics))
        {
            CpuColumn.Visibility = ReadsColumn.Visibility = Visibility.Visible;
            ExaminedColumn.Visibility = Visibility.Collapsed;
            ThreadColumn.Header = "Session";
        }
        AutoRefresh.RefreshRequested += RefreshAsync;
        UpdateColumns();
    }

    internal event Action<ProfileRow>? OpenRequested;

    private async void OnLoadedAsync(object Sender, RoutedEventArgs E)
    {
        if (!LoadedSnapshot)
        {
            await RefreshAsync();
        }
    }

    private void OpenStatement(object Sender, MouseButtonEventArgs E)
    {
        if (E.ChangedButton == MouseButton.Left && Sender is DataGridRow { Item: ProfileRow Row })
        {
            E.Handled = true;
            OpenRequested?.Invoke(Row);
        }
    }

    private async void ChangeModeAsync(object Sender, SelectionChangedEventArgs E)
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
        bool Top = ModePicker.SelectedIndex == 1;
        ThreadColumn.Visibility = Top ? Visibility.Collapsed : Visibility.Visible;
        ExecutionsColumn.Visibility = AverageColumn.Visibility = Top ? Visibility.Visible : Visibility.Collapsed;
        DurationColumn.Header = Top ? "Total (ms)" : "Duration (ms)";
        DatabasePicker.Visibility = Top && Server.Supports(DatabaseFeatures.ProfileDatabaseFilter) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RefreshFromButtonAsync(object Sender, RoutedEventArgs E) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (Closed || Refresh is not null || !IsLoaded)
        {
            return;
        }

        var Operation = new RunningOperation(CanCancelArgument: true);
        Refresh = Operation;
        AutoRefresh.SetRefreshing(true);
        RefreshButton.IsEnabled = ModePicker.IsEnabled = DatabasePicker.IsEnabled = false;
        if (ProfileGrid.Items.Count == 0)
        {
            ProfilerStatus.Text = "Reading statement statistics…";
        }
        try
        {
            var Mode = ModePicker.SelectedIndex == 1 ? ProfileMode.TopStatements : ProfileMode.RecentStatements;
            var Snapshot = await Read(Mode, (string?)DatabasePicker.SelectedItem, Operation.Token);
            if (!Closed)
            {
                LoadedSnapshot = true;
                string? Selected = (ProfileGrid.SelectedItem as ProfileRow)?.Key;
                ProfileGrid.ItemsSource = Snapshot.Rows;
                ProfileGrid.SelectedItem = Snapshot.Rows.FirstOrDefault(Row => Row.Key == Selected);
                ProfilerStatus.Text = Snapshot.UnavailableReason ??
                    $"{Snapshot.Rows.Count:N0} statements · {Snapshot.Source} · {DateTime.Now:T}";
                if (Snapshot.UnavailableReason is not null)
                {
                    AutoRefresh.DisableAutoRefresh();
                }
            }
        }
        catch (OperationCanceledException) when (Operation.Token.IsCancellationRequested)
        {
        }
        catch (Exception Error)
        {
            if (!Closed)
            {
                AutoRefresh.DisableAutoRefresh();
                ProfilerStatus.Text = $"Could not load the profiler. {Error.Message}";
            }
        }
        finally
        {
            try
            {
                await Operation.FinishCancellationAsync();
            }
            catch (AggregateException)
            {
                // Closing the tab releases the profiler operation even if cancellation reported an error.
            }
            Refresh = null;
            RefreshButton.IsEnabled = ModePicker.IsEnabled = DatabasePicker.IsEnabled = !Closed;
            AutoRefresh.SetRefreshing(false);
            Operation.Complete();
        }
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
