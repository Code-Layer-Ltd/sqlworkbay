using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SqlWorkbay.App;

public partial class AutoRefreshControl : UserControl
{
    private static readonly int[] RefreshIntervals = [1, 2, 5, 10, 15, 30, 60];
    private readonly DispatcherTimer Timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Stopwatch Countdown = new();
    private bool Refreshing;
    private bool Closed;

    public AutoRefreshControl()
    {
        InitializeComponent();
        RefreshIntervalInput.ItemsSource = RefreshIntervals;
        RefreshIntervalInput.SelectedItem = 5;
        Timer.Tick += OnCountdownTickAsync;
    }

    internal event Func<Task>? RefreshRequested;

    internal bool IsEnabledByUser => AutoRefreshInput.IsChecked == true;

    internal void DisableAutoRefresh() => AutoRefreshInput.IsChecked = false;

    internal void SetRefreshing(bool RefreshingArgument)
    {
        Refreshing = RefreshingArgument;
        UpdateRefreshSchedule();
    }

    internal void Stop()
    {
        Closed = true;
        UpdateRefreshSchedule();
    }

    private void StopCountdown(object Sender, RoutedEventArgs E) => StopCountdown();

    private void StopCountdown()
    {
        Timer.Stop();
        RefreshIndicator.BeginAnimation(ProgressBar.ValueProperty, null);
    }

    private void UpdateRefreshSchedule(object Sender, RoutedEventArgs E) => UpdateRefreshSchedule();

    private void UpdateRefreshSchedule()
    {
        if (RefreshCountdown is null)
        {
            return;
        }

        StopCountdown();
        bool Active = !Closed && IsLoaded && IsEnabledByUser;
        RefreshCountdown.Visibility = Active ? Visibility.Visible : Visibility.Collapsed;
        if (!Active || RefreshIntervalInput.SelectedItem is not int Seconds)
        {
            return;
        }

        RefreshIndicator.IsIndeterminate = Refreshing;
        if (Refreshing)
        {
            RefreshCountdownText.Text = "Refreshing…";
            return;
        }
        Countdown.Restart();
        RefreshIndicator.BeginAnimation(ProgressBar.ValueProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(Seconds)));
        UpdateCountdownText(Seconds, 0);
        Timer.Start();
    }

    private async void OnCountdownTickAsync(object? Sender, EventArgs E)
    {
        if (RefreshIntervalInput.SelectedItem is int Seconds)
        {
            double Elapsed = Countdown.Elapsed.TotalSeconds;
            UpdateCountdownText(Seconds, Elapsed);
            if (Elapsed >= Seconds && RefreshRequested is { } Refresh)
            {
                Timer.Stop();
                await Refresh();
            }
        }
    }

    private void UpdateCountdownText(int Seconds, double Elapsed)
    {
        string Text = $"Next in {Math.Max(0, Math.Ceiling(Seconds - Elapsed)):0} s";
        if (RefreshCountdownText.Text != Text)
        {
            RefreshCountdownText.Text = Text;
        }
    }
}
