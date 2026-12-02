using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class ServerDiagnosticsPane : UserControl
{
    private readonly WorkbayServer _server;
    private readonly List<ActivitySample> _activity = [];
    private readonly List<DeadlockReport> _observedDeadlocks = [];
    private readonly List<DigestSample> _digestSamples = [];
    private string? _digestDatabase;
    private Dictionary<string, ServerWait> _previousWaits = new(StringComparer.Ordinal);
    private ServerHealth? _previousHealth;
    private RunningOperation? _operation;
    private bool _started;
    private bool _closed;

    internal ServerDiagnosticsPane(WorkbayServer server)
    {
        _server = server;
        InitializeComponent();
        DatabaseChoice[] databases = [new(IsMySql ? "All databases" : "Choose a database", null),
            .. server.DatabaseNodes.Keys.Select(name => new DatabaseChoice(name, name))];
        DatabasePicker.ItemsSource = databases;
        DatabasePicker.SelectedItem = databases.FirstOrDefault(choice => choice.Name == server.Database) ?? databases[0];
        WindowPicker.ItemsSource = new WindowChoice[]
        {
            new("Last hour", 1), new("Last 6 hours", 6), new("Last 24 hours", 24), new("Last 7 days", 168)
        };
        WindowPicker.SelectedIndex = 2;
        EventsTab.Visibility = Show(!IsMySql);
        ShowHistoryButton.Content = IsMySql ? "_Observed Intervals…" : "_Intervals and Waits…";
        SignalColumn.Visibility = Show(!IsMySql);
        DeadlockTimeColumn.Visibility = Show(!IsMySql);
        P95Column.Visibility = ExaminedColumn.Visibility = FirstSeenColumn.Visibility = LastSeenColumn.Visibility = Show(IsMySql);
        ReadsColumn.Visibility = Show(!IsMySql);
        AutoRefresh.RefreshRequested += RefreshAsync;
        UpdateView();
    }

    internal event Action<WorkloadQuery>? OpenQueryRequested;

    private bool IsMySql => _server.Engine == DatabaseEngine.MySql;
    private int WindowHours => (WindowPicker.SelectedItem as WindowChoice)?.Hours ?? 24;
    private WorkloadRanking Ranking => RankingPicker.SelectedIndex == 1 ? WorkloadRanking.Regressions : WorkloadRanking.TotalTime;

    private async void LoadDiagnostics(object sender, RoutedEventArgs e)
    {
        if (!_started)
        {
            _started = true;
            await RefreshAsync();
        }
    }

    private async void ChangeView(object sender, SelectionChangedEventArgs e)
    {
        if (_started && ReferenceEquals(e.Source, Views))
        {
            UpdateView();
            await RefreshAsync();
        }
    }

    private async void ChangeFilter(object sender, SelectionChangedEventArgs e)
    {
        if (_started && _operation is null && !_closed)
        {
            if (ReferenceEquals(Views.SelectedItem, WorkloadTab))
            {
                WorkloadGrid.ItemsSource = null;
            }
            else if (ReferenceEquals(Views.SelectedItem, EventsTab))
            {
                EventsGrid.ItemsSource = null;
            }
            UpdateView();
            await RefreshAsync();
        }
    }

    private void UpdateView()
    {
        bool workload = ReferenceEquals(Views.SelectedItem, WorkloadTab);
        bool events = ReferenceEquals(Views.SelectedItem, EventsTab);
        bool auto = !events && (IsMySql || (!workload && !ReferenceEquals(Views.SelectedItem, DeadlocksTab)));
        if (!auto)
        {
            AutoRefresh.DisableAutoRefresh();
        }
        AutoRefresh.Visibility = Show(auto);
        DatabasePicker.Visibility = Show(workload);
        WindowPicker.Visibility = RankingPicker.Visibility = Show(workload && !IsMySql);
        SessionPicker.Visibility = Show(events);
        PreviousColumn.Visibility = ChangeColumn.Visibility = Show(!IsMySql && Ranking == WorkloadRanking.Regressions);
        UpdateActionButtons();
    }

    private async void RefreshFromButton(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void CancelRefresh(object sender, RoutedEventArgs e)
    {
        _operation?.Cancel();
        CancelButton.IsEnabled = false;
    }

    private Task RefreshAsync() => RunAsync("Reading server diagnostics…", async token =>
    {
        if (ReferenceEquals(Views.SelectedItem, HealthTab))
        {
            var snapshot = await _server.ReadServerHealthAsync(token);
            token.ThrowIfCancellationRequested();
            HealthGrid.ItemsSource = snapshot.Metrics;
            UpdateActivity(snapshot);
            SetStatus(snapshot.Source, snapshot.Note, $"{snapshot.Metrics.Count} metrics");
        }
        else if (ReferenceEquals(Views.SelectedItem, WaitsTab))
        {
            var snapshot = await _server.ReadServerWaitsAsync(token);
            token.ThrowIfCancellationRequested();
            ShowWaits(snapshot);
        }
        else if (ReferenceEquals(Views.SelectedItem, BlockingTab))
        {
            var snapshot = await _server.ReadBlockingAsync(token);
            token.ThrowIfCancellationRequested();
            var previous = BlockingGrid.SelectedItem as BlockingWait;
            BlockingGrid.ItemsSource = snapshot.Rows;
            BlockingGrid.SelectedItem = snapshot.Rows.FirstOrDefault(row => previous is not null &&
                (row.WaitingSession, row.BlockingSession, row.Resource) == (previous.WaitingSession, previous.BlockingSession, previous.Resource));
            SetStatus(snapshot.Source, snapshot.Note, snapshot.Rows.Count == 0 ? "No blocking relationships returned" :
                $"{snapshot.Rows.Count:N0} blocking relationships");
        }
        else if (ReferenceEquals(Views.SelectedItem, DeadlocksTab))
        {
            var snapshot = await _server.ReadDeadlocksAsync(token);
            token.ThrowIfCancellationRequested();
            ShowDeadlocks(snapshot);
        }
        else if (ReferenceEquals(Views.SelectedItem, WorkloadTab))
        {
            string? database = (DatabasePicker.SelectedItem as DatabaseChoice)?.Name;
            var snapshot = await _server.ReadWorkloadAsync(database, WindowHours, Ranking, token);
            token.ThrowIfCancellationRequested();
            if (IsMySql)
            {
                RecordDigests(database, snapshot.Rows);
            }
            string? key = (WorkloadGrid.SelectedItem as WorkloadQuery)?.Key;
            WorkloadGrid.ItemsSource = snapshot.Rows;
            WorkloadGrid.SelectedItem = snapshot.Rows.FirstOrDefault(row => row.Key == key);
            SetStatus(snapshot.Source, snapshot.Note, $"{snapshot.Rows.Count:N0} statements");
        }
        else
        {
            await RefreshEventsAsync(token);
        }
    });

    private void RecordDigests(string? database, IReadOnlyList<WorkloadQuery> rows)
    {
        if (database != _digestDatabase)
        {
            _digestSamples.Clear();
            _digestDatabase = database;
        }
        _digestSamples.Add(new DigestSample(DateTimeOffset.UtcNow, rows.ToDictionary(row => row.Key,
            row => new DigestCounter(row.Executions, row.TotalMs, row.Errors, row.FirstSeen), StringComparer.Ordinal)));
        if (_digestSamples.Count > 60)
        {
            _digestSamples.RemoveAt(0);
        }
    }

    private QueryWorkloadDetail ReadObservedIntervals(string key)
    {
        var intervals = new List<QueryInterval>();
        for (int index = _digestSamples.Count - 1; index > 0; index--)
        {
            var before = _digestSamples[index - 1];
            var after = _digestSamples[index];
            if (before.Counters.TryGetValue(key, out var previous) && after.Counters.TryGetValue(key, out var current) &&
                current.FirstSeen == previous.FirstSeen && current.Executions > previous.Executions &&
                current.TotalMs >= previous.TotalMs && current.Errors >= previous.Errors)
            {
                ulong executions = current.Executions - previous.Executions;
                double total = current.TotalMs - previous.TotalMs;
                intervals.Add(new QueryInterval(before.Time, after.Time, executions, total / executions,
                    total, current.Errors - previous.Errors));
            }
        }
        string note = "Intervals compare matching digest counters from up to 60 refreshes in this tab.";
        if (intervals.Count == 0)
        {
            note += " Two samples with activity for this digest are needed.";
        }
        return new QueryWorkloadDetail(intervals, [], note);
    }

    private void ShowWaits(DiagnosticResult<ServerWait> snapshot)
    {
        var rows = snapshot.Rows.Select(wait =>
        {
            if (_previousWaits.TryGetValue(wait.Name, out var previous) && wait.Count >= previous.Count && wait.TotalMs >= previous.TotalMs)
            {
                return wait with { RecentMs = wait.TotalMs - previous.TotalMs };
            }
            return wait;
        }).OrderByDescending(wait => wait.RecentMs).ThenByDescending(wait => wait.TotalMs).ToArray();
        _previousWaits = snapshot.Rows.ToDictionary(wait => wait.Name, StringComparer.Ordinal);
        WaitsGrid.ItemsSource = rows;
        SetStatus(snapshot.Source, snapshot.Note, $"{rows.Length:N0} wait types");
    }

    private void ShowDeadlocks(DiagnosticResult<DeadlockReport> snapshot)
    {
        var previous = DeadlocksGrid.SelectedItem as DeadlockReport;
        IReadOnlyList<DeadlockReport> reports = snapshot.Rows;
        if (IsMySql)
        {
            foreach (var report in snapshot.Rows)
            {
                if (!_observedDeadlocks.Any(existing => existing.Detail == report.Detail))
                {
                    _observedDeadlocks.Insert(0, report);
                }
            }
            if (_observedDeadlocks.Count > 50)
            {
                _observedDeadlocks.RemoveRange(50, _observedDeadlocks.Count - 50);
            }
            reports = _observedDeadlocks.ToArray();
        }
        DeadlocksGrid.ItemsSource = reports;
        DeadlocksGrid.SelectedItem = reports.FirstOrDefault(report => report.Detail == previous?.Detail) ?? reports.FirstOrDefault();
        SetStatus(snapshot.Source, snapshot.Note, $"{reports.Count:N0} retained reports");
    }

    private async Task RefreshEventsAsync(CancellationToken token)
    {
        var catalog = _server.SqlServer!;
        string? selected = (SessionPicker.SelectedItem as DiagnosticEventSession)?.Name;
        var sessions = await catalog.ListEventSessionsAsync(token);
        token.ThrowIfCancellationRequested();
        var session = sessions.Rows.FirstOrDefault(item => item.Name == selected) ??
            sessions.Rows.FirstOrDefault(item => item.Name == "system_health") ?? sessions.Rows.FirstOrDefault();
        SessionPicker.ItemsSource = sessions.Rows;
        SessionPicker.SelectedItem = session;
        if (session is null)
        {
            EventsGrid.ItemsSource = null;
            SetStatus(sessions.Source, sessions.Note, "No readable sessions");
            return;
        }
        var snapshot = await catalog.ReadSessionEventsAsync(session.Name, token);
        token.ThrowIfCancellationRequested();
        EventsGrid.ItemsSource = snapshot.Rows;
        SetStatus(snapshot.Source, snapshot.Note, $"{snapshot.Rows.Count:N0} events");
    }

    private void UpdateActivity(ServerHealth snapshot)
    {
        double? rate = null;
        if (_previousHealth is { ActivityCount: { } previous, UptimeSeconds: { } previousUptime } before &&
            snapshot is { ActivityCount: { } count, UptimeSeconds: { } uptime })
        {
            double elapsed = (snapshot.CapturedAt - before.CapturedAt).TotalSeconds;
            if (elapsed > 0 && count >= previous && uptime >= previousUptime && Math.Abs(uptime - previousUptime - elapsed) < 5)
            {
                rate = (count - previous) / elapsed;
            }
        }
        if (rate is null)
        {
            _activity.Clear();
        }
        else
        {
            _activity.Add(new ActivitySample(snapshot.CapturedAt, rate.Value));
            if (_activity.Count > 90)
            {
                _activity.RemoveAt(0);
            }
        }
        _previousHealth = snapshot;
        ActivityHeading.Text = rate is { } current ? $"{snapshot.ActivityLabel} · {current:N2}" : snapshot.ActivityLabel;
        ActivityNote.Text = snapshot.ActivityCount is null ? "The server returned no activity counter." :
            _activity.Count == 0 ? "Refresh again to measure activity between samples." :
            $"Observed {_activity[0].Time.LocalDateTime:T} to {_activity[^1].Time.LocalDateTime:T} · " +
            $"Peak {_activity.Max(sample => sample.Rate):N2}/sec · Samples are kept in this tab.";
        DrawChart();
    }

    private void ResizeChart(object sender, SizeChangedEventArgs e) => DrawChart();

    private void DrawChart()
    {
        ActivityChart.Children.Clear();
        if (_activity.Count == 0 || ActivityChart.ActualWidth <= 0 || ActivityChart.ActualHeight <= 0)
        {
            return;
        }
        double seconds = (_activity[^1].Time - _activity[0].Time).TotalSeconds;
        double peak = Math.Max(1, _activity.Max(sample => sample.Rate));
        double width = ActivityChart.ActualWidth;
        double height = ActivityChart.ActualHeight - 3;
        var points = _activity.Select(sample => new Point(
            seconds == 0 ? width / 2 : 1 + (sample.Time - _activity[0].Time).TotalSeconds / seconds * (width - 2),
            1 + (1 - sample.Rate / peak) * height)).ToArray();
        if (points.Length == 1)
        {
            var marker = new Ellipse { Width = 6, Height = 6 };
            marker.SetResourceReference(Shape.FillProperty, "Accent");
            Canvas.SetLeft(marker, points[0].X - 3);
            Canvas.SetTop(marker, points[0].Y - 3);
            ActivityChart.Children.Add(marker);
        }
        else
        {
            var line = new Polyline { Points = new PointCollection(points), StrokeThickness = 2 };
            line.SetResourceReference(Shape.StrokeProperty, "Accent");
            ActivityChart.Children.Add(line);
        }
    }

    private void SelectBlocking(object sender, SelectionChangedEventArgs e)
    {
        BlockingDetail.Text = BlockingGrid.SelectedItem is BlockingWait wait
            ? $"Waiting session {wait.WaitingSession?.ToString() ?? "(unavailable)"}\n{wait.WaitingStatement ?? "(statement unavailable)"}\n\n" +
              $"Blocking session {wait.BlockingSession?.ToString() ?? "(unavailable)"}\n{wait.BlockingStatement ?? "(no visible statement)"}"
            : "";
    }

    private void SelectWorkload(object sender, SelectionChangedEventArgs e) => UpdateActionButtons();

    private void OpenQuery(object sender, RoutedEventArgs e)
    {
        if (WorkloadGrid.SelectedItem is WorkloadQuery query && !_closed && _operation is null)
        {
            OpenQueryRequested?.Invoke(query);
        }
    }

    private async void ShowQueryHistory(object sender, RoutedEventArgs e)
    {
        if (WorkloadGrid.SelectedItem is not WorkloadQuery query || _closed || _operation is not null)
        {
            return;
        }
        if (IsMySql)
        {
            new QueryWorkloadDialog(query, ReadObservedIntervals(query.Key), showWaits: false) { Owner = Window.GetWindow(this) }.ShowDialog();
            return;
        }
        int hours = WindowHours;
        string previous = StatusText.Text;
        QueryWorkloadDetail? detail = null;
        await RunAsync("Reading Query Store intervals…", async token =>
        {
            var snapshot = await _server.ReadWorkloadDetailAsync(query, hours, token);
            token.ThrowIfCancellationRequested();
            detail = snapshot;
            StatusText.Text = previous;
        });
        if (!_closed && detail is not null)
        {
            new QueryWorkloadDialog(query, detail, showWaits: true) { Owner = Window.GetWindow(this) }.ShowDialog();
        }
    }

    private async Task RunAsync(string activity, Func<CancellationToken, Task> work)
    {
        if (_closed || _operation is not null || !IsLoaded)
        {
            return;
        }
        var operation = new RunningOperation(canCancel: true);
        _operation = operation;
        SetBusy(true);
        StatusText.Text = activity;
        try
        {
            await work(operation.Token);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
            StatusText.Text = "Refresh cancelled.";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Diagnostics could not refresh. {exception.Message}";
        }
        finally
        {
            try
            {
                await operation.FinishCancellationAsync();
            }
            catch (AggregateException)
            {
                // The operation has stopped and the tab can close.
            }
            _operation = null;
            SetBusy(false);
            operation.Complete();
        }
    }

    internal async Task CloseAsync()
    {
        _closed = true;
        AutoRefresh.Stop();
        if (_operation is { } operation)
        {
            operation.Cancel();
            await operation.Completion;
        }
    }

    private void SetBusy(bool busy)
    {
        Views.IsEnabled = RefreshButton.IsEnabled = DatabasePicker.IsEnabled = WindowPicker.IsEnabled =
            RankingPicker.IsEnabled = SessionPicker.IsEnabled = !busy && !_closed;
        CancelButton.Visibility = Show(busy);
        CancelButton.IsEnabled = busy;
        AutoRefresh.SetRefreshing(busy);
        UpdateActionButtons();
    }

    private void UpdateActionButtons()
    {
        bool ready = !_closed && _operation is null && WorkloadGrid.SelectedItem is WorkloadQuery;
        OpenQueryButton.IsEnabled = ready;
        ShowHistoryButton.IsEnabled = ready;
    }

    private void SetStatus(string source, string? note, string stats) =>
        StatusText.Text = $"{source} · {stats} · Updated {DateTime.Now:T}" + (string.IsNullOrWhiteSpace(note) ? "" : $"\n{note}");

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private sealed record DatabaseChoice(string Label, string? Name);
    private sealed record WindowChoice(string Label, int Hours);
    private sealed record ActivitySample(DateTimeOffset Time, double Rate);
    private sealed record DigestCounter(ulong Executions, double TotalMs, ulong Errors, DateTimeOffset? FirstSeen);
    private sealed record DigestSample(DateTimeOffset Time, Dictionary<string, DigestCounter> Counters);
}
