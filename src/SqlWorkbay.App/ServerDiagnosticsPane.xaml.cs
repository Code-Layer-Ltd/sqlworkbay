using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class ServerDiagnosticsPane : UserControl
{
    private readonly WorkbayServer Server;
    private readonly List<ActivitySample> Activity = [];
    private readonly List<DeadlockReport> ObservedDeadlocks = [];
    private readonly List<DigestSample> DigestSamples = [];
    private string? DigestDatabase;
    private Dictionary<string, ServerWait> PreviousWaits = new(StringComparer.Ordinal);
    private ServerHealth? PreviousHealth;
    private RunningOperation? Operation;
    private bool Started;
    private bool Closed;

    internal ServerDiagnosticsPane(WorkbayServer TargetServer)
    {
        Server = TargetServer;
        InitializeComponent();
        DatabaseChoice[] Databases = [new(HasWorkloadHistory ? "Choose a database" : "All databases", null),
            .. TargetServer.DatabaseNodes.Keys.Select(Name => new DatabaseChoice(Name, Name))];
        DatabasePicker.ItemsSource = Databases;
        DatabasePicker.SelectedItem = Databases.FirstOrDefault(Choice => Choice.Name == TargetServer.Database) ?? Databases[0];
        WindowPicker.ItemsSource = new WindowChoice[]
        {
            new("Last hour", 1), new("Last 6 hours", 6), new("Last 24 hours", 24), new("Last 7 days", 168)
        };
        WindowPicker.SelectedIndex = 2;
        EventsTab.Visibility = Show(Server.Supports(DatabaseFeatures.DiagnosticEvents));
        EventsTab.Header = Labels.EventSource;
        AutomationProperties.SetName(SessionPicker, Labels.EventSession);
        AutomationProperties.SetName(EventsGrid, $"Retained {Labels.EventSource}");
        ShowHistoryButton.Content = HasWorkloadHistory ? "_Intervals and Waits…" : "_Observed Intervals…";
        SignalColumn.Visibility = Show(Server.Supports(DatabaseFeatures.WaitSignalTime));
        DeadlockTimeColumn.Visibility = Show(!Server.Supports(DatabaseFeatures.ObservedDeadlocks));
        P95Column.Visibility = ExaminedColumn.Visibility = FirstSeenColumn.Visibility = LastSeenColumn.Visibility = Show(!HasWorkloadHistory);
        ReadsColumn.Visibility = Show(HasWorkloadHistory);
        AutoRefresh.RefreshRequested += RefreshAsync;
        UpdateView();
    }

    internal event Action<WorkloadQuery>? OpenQueryRequested;

    private DiagnosticsPresentation Labels => Server.Provider.Diagnostics ?? DiagnosticsPresentation.Default;
    private bool HasWorkloadHistory => Server.Supports(DatabaseFeatures.WorkloadHistory);
    private int WindowHours => (WindowPicker.SelectedItem as WindowChoice)?.Hours ?? 24;
    private WorkloadRanking Ranking => RankingPicker.SelectedIndex == 1 ? WorkloadRanking.Regressions : WorkloadRanking.TotalTime;

    private async void LoadDiagnosticsAsync(object Sender, RoutedEventArgs E)
    {
        if (!Started)
        {
            Started = true;
            await RefreshAsync();
        }
    }

    private async void ChangeViewAsync(object Sender, SelectionChangedEventArgs E)
    {
        if (Started && ReferenceEquals(E.Source, Views))
        {
            UpdateView();
            await RefreshAsync();
        }
    }

    private async void ChangeFilterAsync(object Sender, SelectionChangedEventArgs E)
    {
        if (Started && Operation is null && !Closed)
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
        bool Workload = ReferenceEquals(Views.SelectedItem, WorkloadTab);
        bool Events = ReferenceEquals(Views.SelectedItem, EventsTab);
        bool Auto = !Events && (!Workload || !HasWorkloadHistory) &&
            (!ReferenceEquals(Views.SelectedItem, DeadlocksTab) || Server.Supports(DatabaseFeatures.ObservedDeadlocks));
        if (!Auto)
        {
            AutoRefresh.DisableAutoRefresh();
        }
        AutoRefresh.Visibility = Show(Auto);
        DatabasePicker.Visibility = Show(Workload);
        WindowPicker.Visibility = RankingPicker.Visibility = Show(Workload && HasWorkloadHistory);
        SessionPicker.Visibility = Show(Events);
        PreviousColumn.Visibility = ChangeColumn.Visibility = Show(HasWorkloadHistory && Ranking == WorkloadRanking.Regressions);
        UpdateActionButtons();
    }

    private async void RefreshFromButtonAsync(object Sender, RoutedEventArgs E) => await RefreshAsync();

    private void CancelRefresh(object Sender, RoutedEventArgs E)
    {
        Operation?.Cancel();
        CancelButton.IsEnabled = false;
    }

    private Task RefreshAsync() => RunAsync("Reading server diagnostics…", async Token =>
    {
        if (ReferenceEquals(Views.SelectedItem, HealthTab))
        {
            var Snapshot = await Server.Connection.ReadServerHealthAsync(Token);
            Token.ThrowIfCancellationRequested();
            HealthGrid.ItemsSource = Snapshot.Metrics;
            UpdateActivity(Snapshot);
            SetStatus(Snapshot.Source, Snapshot.Note, $"{Snapshot.Metrics.Count} metrics");
        }
        else if (ReferenceEquals(Views.SelectedItem, WaitsTab))
        {
            var Snapshot = await Server.Connection.ReadServerWaitsAsync(Token);
            Token.ThrowIfCancellationRequested();
            ShowWaits(Snapshot);
        }
        else if (ReferenceEquals(Views.SelectedItem, BlockingTab))
        {
            var Snapshot = await Server.Connection.ReadBlockingAsync(Token);
            Token.ThrowIfCancellationRequested();
            var Previous = BlockingGrid.SelectedItem as BlockingWait;
            BlockingGrid.ItemsSource = Snapshot.Rows;
            BlockingGrid.SelectedItem = Snapshot.Rows.FirstOrDefault(Row => Previous is not null &&
                (Row.WaitingSession, Row.BlockingSession, Row.Resource) == (Previous.WaitingSession, Previous.BlockingSession, Previous.Resource));
            SetStatus(Snapshot.Source, Snapshot.Note, Snapshot.Rows.Count == 0 ? "No blocking relationships returned" :
                $"{Snapshot.Rows.Count:N0} blocking relationships");
        }
        else if (ReferenceEquals(Views.SelectedItem, DeadlocksTab))
        {
            var Snapshot = await Server.Connection.ReadDeadlocksAsync(Token);
            Token.ThrowIfCancellationRequested();
            ShowDeadlocks(Snapshot);
        }
        else if (ReferenceEquals(Views.SelectedItem, WorkloadTab))
        {
            string? Database = (DatabasePicker.SelectedItem as DatabaseChoice)?.Name;
            var Snapshot = await Server.Connection.ReadWorkloadAsync(Database, WindowHours, Ranking, Token);
            Token.ThrowIfCancellationRequested();
            if (!HasWorkloadHistory)
            {
                RecordDigests(Database, Snapshot.Rows);
            }
            string? Key = (WorkloadGrid.SelectedItem as WorkloadQuery)?.Key;
            WorkloadGrid.ItemsSource = Snapshot.Rows;
            WorkloadGrid.SelectedItem = Snapshot.Rows.FirstOrDefault(Row => Row.Key == Key);
            SetStatus(Snapshot.Source, Snapshot.Note, $"{Snapshot.Rows.Count:N0} statements");
        }
        else
        {
            await RefreshEventsAsync(Token);
        }
    });

    private void RecordDigests(string? Database, IReadOnlyList<WorkloadQuery> Rows)
    {
        if (Database != DigestDatabase)
        {
            DigestSamples.Clear();
            DigestDatabase = Database;
        }
        DigestSamples.Add(new DigestSample(DateTimeOffset.UtcNow, Rows.ToDictionary(Row => Row.Key,
            Row => new DigestCounter(Row.Executions, Row.TotalMs, Row.Errors, Row.FirstSeen), StringComparer.Ordinal)));
        if (DigestSamples.Count > 60)
        {
            DigestSamples.RemoveAt(0);
        }
    }

    private QueryWorkloadDetail ReadObservedIntervals(string Key)
    {
        var Intervals = new List<QueryInterval>();
        for (int Index = DigestSamples.Count - 1; Index > 0; Index--)
        {
            var Before = DigestSamples[Index - 1];
            var After = DigestSamples[Index];
            if (Before.Counters.TryGetValue(Key, out var Previous) && After.Counters.TryGetValue(Key, out var Current) &&
                Current.FirstSeen == Previous.FirstSeen && Current.Executions > Previous.Executions &&
                Current.TotalMs >= Previous.TotalMs && Current.Errors >= Previous.Errors)
            {
                ulong Executions = Current.Executions - Previous.Executions;
                double Total = Current.TotalMs - Previous.TotalMs;
                Intervals.Add(new QueryInterval(Before.Time, After.Time, Executions, Total / Executions,
                    Total, Current.Errors - Previous.Errors));
            }
        }
        string Note = "Intervals compare matching digest counters from up to 60 refreshes in this tab.";
        if (Intervals.Count == 0)
        {
            Note += " Two samples with activity for this digest are needed.";
        }
        return new QueryWorkloadDetail(Intervals, [], Note);
    }

    private void ShowWaits(DiagnosticResult<ServerWait> Snapshot)
    {
        var Rows = Snapshot.Rows.Select(Wait =>
        {
            if (PreviousWaits.TryGetValue(Wait.Name, out var Previous) && Wait.Count >= Previous.Count && Wait.TotalMs >= Previous.TotalMs)
            {
                return Wait with { RecentMs = Wait.TotalMs - Previous.TotalMs };
            }
            return Wait;
        }).OrderByDescending(Wait => Wait.RecentMs).ThenByDescending(Wait => Wait.TotalMs).ToArray();
        PreviousWaits = Snapshot.Rows.ToDictionary(Wait => Wait.Name, StringComparer.Ordinal);
        WaitsGrid.ItemsSource = Rows;
        SetStatus(Snapshot.Source, Snapshot.Note, $"{Rows.Length:N0} wait types");
    }

    private void ShowDeadlocks(DiagnosticResult<DeadlockReport> Snapshot)
    {
        var Previous = DeadlocksGrid.SelectedItem as DeadlockReport;
        IReadOnlyList<DeadlockReport> Reports = Snapshot.Rows;
        if (Server.Supports(DatabaseFeatures.ObservedDeadlocks))
        {
            foreach (var Report in Snapshot.Rows)
            {
                if (!ObservedDeadlocks.Any(Existing => Existing.Detail == Report.Detail))
                {
                    ObservedDeadlocks.Insert(0, Report);
                }
            }
            if (ObservedDeadlocks.Count > 50)
            {
                ObservedDeadlocks.RemoveRange(50, ObservedDeadlocks.Count - 50);
            }
            Reports = ObservedDeadlocks.ToArray();
        }
        DeadlocksGrid.ItemsSource = Reports;
        DeadlocksGrid.SelectedItem = Reports.FirstOrDefault(Report => Report.Detail == Previous?.Detail) ??
            (Reports.Count > 0 ? Reports[0] : null);
        SetStatus(Snapshot.Source, Snapshot.Note, $"{Reports.Count:N0} retained reports");
    }

    private async Task RefreshEventsAsync(CancellationToken Token)
    {
        string? Selected = (SessionPicker.SelectedItem as DiagnosticEventSession)?.Name;
        var Sessions = await Server.Connection.ListEventSessionsAsync(Token);
        Token.ThrowIfCancellationRequested();
        var Session = Sessions.Rows.FirstOrDefault(Item => Item.Name == Selected) ??
            Sessions.Rows.FirstOrDefault(Item => Item.Name == Server.Provider.DefaultEventSession) ??
            (Sessions.Rows.Count > 0 ? Sessions.Rows[0] : null);
        SessionPicker.ItemsSource = Sessions.Rows;
        SessionPicker.SelectedItem = Session;
        if (Session is null)
        {
            EventsGrid.ItemsSource = null;
            SetStatus(Sessions.Source, Sessions.Note, "No readable sessions");
            return;
        }
        var Snapshot = await Server.Connection.ReadSessionEventsAsync(Session.Name, Token);
        Token.ThrowIfCancellationRequested();
        EventsGrid.ItemsSource = Snapshot.Rows;
        SetStatus(Snapshot.Source, Snapshot.Note, $"{Snapshot.Rows.Count:N0} events");
    }

    private void UpdateActivity(ServerHealth Snapshot)
    {
        double? Rate = null;
        if (PreviousHealth is { ActivityCount: { } Previous, UptimeSeconds: { } PreviousUptime } Before &&
            Snapshot is { ActivityCount: { } Count, UptimeSeconds: { } Uptime })
        {
            double Elapsed = (Snapshot.CapturedAt - Before.CapturedAt).TotalSeconds;
            if (Elapsed > 0 && Count >= Previous && Uptime >= PreviousUptime && Math.Abs(Uptime - PreviousUptime - Elapsed) < 5)
            {
                Rate = (Count - Previous) / Elapsed;
            }
        }
        if (Rate is null)
        {
            Activity.Clear();
        }
        else
        {
            Activity.Add(new ActivitySample(Snapshot.CapturedAt, Rate.Value));
            if (Activity.Count > 90)
            {
                Activity.RemoveAt(0);
            }
        }
        PreviousHealth = Snapshot;
        ActivityHeading.Text = Rate is { } Current ? $"{Snapshot.ActivityLabel} · {Current:N2}" : Snapshot.ActivityLabel;
        ActivityNote.Text = Snapshot.ActivityCount is null ? "The server returned no activity counter." :
            Activity.Count == 0 ? "Refresh again to measure activity between samples." :
            $"Observed {Activity[0].Time.LocalDateTime:T} to {Activity[^1].Time.LocalDateTime:T} · " +
            $"Peak {Activity.Max(Sample => Sample.Rate):N2}/sec · Samples are kept in this tab.";
        DrawChart();
    }

    private void ResizeChart(object Sender, SizeChangedEventArgs E) => DrawChart();

    private void DrawChart()
    {
        ActivityChart.Children.Clear();
        if (Activity.Count == 0 || ActivityChart.ActualWidth <= 0 || ActivityChart.ActualHeight <= 0)
        {
            return;
        }
        double Seconds = (Activity[^1].Time - Activity[0].Time).TotalSeconds;
        double Peak = Math.Max(1, Activity.Max(Sample => Sample.Rate));
        double WidthValue = ActivityChart.ActualWidth;
        double HeightValue = ActivityChart.ActualHeight - 3;
        var PointsValue = Activity.Select(Sample => new Point(
            Seconds == 0 ? WidthValue / 2 : 1 + ((Sample.Time - Activity[0].Time).TotalSeconds / Seconds * (WidthValue - 2)),
            1 + ((1 - (Sample.Rate / Peak)) * HeightValue))).ToArray();
        if (PointsValue.Length == 1)
        {
            var Marker = new Ellipse { Width = 6, Height = 6 };
            Marker.SetResourceReference(Shape.FillProperty, "Accent");
            Canvas.SetLeft(Marker, PointsValue[0].X - 3);
            Canvas.SetTop(Marker, PointsValue[0].Y - 3);
            ActivityChart.Children.Add(Marker);
        }
        else
        {
            var Line = new Polyline { Points = new PointCollection(PointsValue), StrokeThickness = 2 };
            Line.SetResourceReference(Shape.StrokeProperty, "Accent");
            ActivityChart.Children.Add(Line);
        }
    }

    private void SelectBlocking(object Sender, SelectionChangedEventArgs E)
    {
        BlockingDetail.Text = BlockingGrid.SelectedItem is BlockingWait Wait
            ? $"Waiting session {Wait.WaitingSession?.ToString() ?? "(unavailable)"}\n{Wait.WaitingStatement ?? "(statement unavailable)"}\n\n" +
              $"Blocking session {Wait.BlockingSession?.ToString() ?? "(unavailable)"}\n{Wait.BlockingStatement ?? "(no visible statement)"}"
            : "";
    }

    private void SelectWorkload(object Sender, SelectionChangedEventArgs E) => UpdateActionButtons();

    private void OpenQuery(object Sender, RoutedEventArgs E)
    {
        if (WorkloadGrid.SelectedItem is WorkloadQuery Query && !Closed && Operation is null)
        {
            OpenQueryRequested?.Invoke(Query);
        }
    }

    private async void ShowQueryHistoryAsync(object Sender, RoutedEventArgs E)
    {
        if (WorkloadGrid.SelectedItem is not WorkloadQuery Query || Closed || Operation is not null)
        {
            return;
        }
        if (!HasWorkloadHistory)
        {
            new QueryWorkloadDialog(Query, ReadObservedIntervals(Query.Key), ShowWaits: false) { Owner = Window.GetWindow(this) }.ShowDialog();
            return;
        }
        int Hours = WindowHours;
        string Previous = StatusText.Text;
        QueryWorkloadDetail? Detail = null;
        await RunAsync(Labels.LoadingHistory, async Token =>
        {
            var Snapshot = await Server.Connection.ReadWorkloadDetailAsync(Query, Hours, Token);
            Token.ThrowIfCancellationRequested();
            Detail = Snapshot;
            StatusText.Text = Previous;
        });
        if (!Closed && Detail is not null)
        {
            new QueryWorkloadDialog(Query, Detail, ShowWaits: true, Labels) { Owner = Window.GetWindow(this) }.ShowDialog();
        }
    }

    private async Task RunAsync(string Activity, Func<CancellationToken, Task> Work)
    {
        if (Closed || Operation is not null || !IsLoaded)
        {
            return;
        }
        var CurrentOperation = new RunningOperation(CanCancelArgument: true);
        Operation = CurrentOperation;
        SetBusy(true);
        StatusText.Text = Activity;
        try
        {
            await Work(CurrentOperation.Token);
        }
        catch (OperationCanceledException) when (CurrentOperation.Token.IsCancellationRequested)
        {
            StatusText.Text = "Refresh cancelled.";
        }
        catch (Exception Error)
        {
            StatusText.Text = $"Diagnostics could not refresh. {Error.Message}";
        }
        finally
        {
            try
            {
                await CurrentOperation.FinishCancellationAsync();
            }
            catch (AggregateException)
            {
                // The operation has stopped and the tab can close.
            }
            Operation = null;
            SetBusy(false);
            CurrentOperation.Complete();
        }
    }

    internal async Task CloseAsync()
    {
        Closed = true;
        AutoRefresh.Stop();
        if (Operation is { } CurrentOperation)
        {
            CurrentOperation.Cancel();
            await CurrentOperation.Completion;
        }
    }

    private void SetBusy(bool Busy)
    {
        Views.IsEnabled = RefreshButton.IsEnabled = DatabasePicker.IsEnabled = WindowPicker.IsEnabled =
            RankingPicker.IsEnabled = SessionPicker.IsEnabled = !Busy && !Closed;
        CancelButton.Visibility = Show(Busy);
        CancelButton.IsEnabled = Busy;
        AutoRefresh.SetRefreshing(Busy);
        UpdateActionButtons();
    }

    private void UpdateActionButtons()
    {
        bool Ready = !Closed && Operation is null && WorkloadGrid.SelectedItem is WorkloadQuery;
        OpenQueryButton.IsEnabled = Ready;
        ShowHistoryButton.IsEnabled = Ready;
    }

    private void SetStatus(string Source, string? Note, string Stats) =>
        StatusText.Text = $"{Source} · {Stats} · Updated {DateTime.Now:T}" + (string.IsNullOrWhiteSpace(Note) ? "" : $"\n{Note}");

    private static Visibility Show(bool Visible) => Visible ? Visibility.Visible : Visibility.Collapsed;

    private sealed record DatabaseChoice(string Label, string? Name);
    private sealed record WindowChoice(string Label, int Hours);
    private sealed record ActivitySample(DateTimeOffset Time, double Rate);
    private sealed record DigestCounter(ulong Executions, double TotalMs, ulong Errors, DateTimeOffset? FirstSeen);
    private sealed record DigestSample(DateTimeOffset Time, Dictionary<string, DigestCounter> Counters);
}
