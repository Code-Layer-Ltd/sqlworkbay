using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SqlWorkbay.App;

public partial class AutoRefreshControl : UserControl
{
    private static readonly int[] RefreshIntervals = [1, 2, 5, 10, 15, 30, 60];
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Stopwatch _countdown = new();
    private bool _refreshing;
    private bool _closed;

    public AutoRefreshControl()
    {
        InitializeComponent();
        RefreshIntervalInput.ItemsSource = RefreshIntervals;
        RefreshIntervalInput.SelectedItem = 5;
        _timer.Tick += OnCountdownTick;
    }

    internal event Func<Task>? RefreshRequested;

    internal bool IsEnabledByUser => AutoRefreshInput.IsChecked == true;

    internal void DisableAutoRefresh() => AutoRefreshInput.IsChecked = false;

    internal void SetRefreshing(bool refreshing)
    {
        _refreshing = refreshing;
        UpdateRefreshSchedule();
    }

    internal void Stop()
    {
        _closed = true;
        UpdateRefreshSchedule();
    }

    private void StopCountdown(object sender, RoutedEventArgs e) => StopCountdown();

    private void StopCountdown()
    {
        _timer.Stop();
        RefreshIndicator.BeginAnimation(ProgressBar.ValueProperty, null);
    }

    private void UpdateRefreshSchedule(object sender, RoutedEventArgs e) => UpdateRefreshSchedule();

    private void UpdateRefreshSchedule()
    {
        if (RefreshCountdown is null)
        {
            return;
        }

        StopCountdown();
        bool active = !_closed && IsLoaded && IsEnabledByUser;
        RefreshCountdown.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (!active || RefreshIntervalInput.SelectedItem is not int seconds)
        {
            return;
        }

        RefreshIndicator.IsIndeterminate = _refreshing;
        if (_refreshing)
        {
            RefreshCountdownText.Text = "Refreshing…";
            return;
        }
        _countdown.Restart();
        RefreshIndicator.BeginAnimation(ProgressBar.ValueProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(seconds)));
        UpdateCountdownText(seconds, 0);
        _timer.Start();
    }

    private async void OnCountdownTick(object? sender, EventArgs e)
    {
        if (RefreshIntervalInput.SelectedItem is int seconds)
        {
            double elapsed = _countdown.Elapsed.TotalSeconds;
            UpdateCountdownText(seconds, elapsed);
            if (elapsed >= seconds && RefreshRequested is { } refresh)
            {
                _timer.Stop();
                await refresh();
            }
        }
    }

    private void UpdateCountdownText(int seconds, double elapsed)
    {
        string text = $"Next in {Math.Max(0, Math.Ceiling(seconds - elapsed)):0} s";
        if (RefreshCountdownText.Text != text)
        {
            RefreshCountdownText.Text = text;
        }
    }
}
