using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private const string ProjectUrl = "https://github.com/Code-Layer-Ltd/sqlworkbay";
    private const int DwmWindowCornerPreference = 33;
    private const int DwmBorderColor = 34;
    private const uint DwmRoundCorners = 2;
    private const uint WindowBorderColor = 0x00312B25; // RGB #252B31 in COLORREF byte order.
    private DispatcherTimer? _windowMenuTimer;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Windows draws the outline and corners in the restored state.
        IntPtr handle = new WindowInteropHelper(this).Handle;
        uint corners = DwmRoundCorners;
        uint borderColor = WindowBorderColor;
        _ = DwmSetWindowAttribute(handle, DwmWindowCornerPreference, in corners, sizeof(uint));
        _ = DwmSetWindowAttribute(handle, DwmBorderColor, in borderColor, sizeof(uint));
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, in uint value, int valueSize);

    private void OpenNewIssue(object sender, RoutedEventArgs e) => OpenHelpPage(ProjectUrl + "/issues/new");

    private void OpenProjectHome(object sender, RoutedEventArgs e) => OpenHelpPage(ProjectUrl);

    private void OpenHelpPage(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, $"The help page could not open. {exception.Message}", "SQL Workbay Help",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void QueueWindowMenu(object sender, RoutedEventArgs e)
    {
        _windowMenuTimer?.Stop();
        // The native menu takes over mouse input, so let Windows finish detecting a double-click first.
        _windowMenuTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(GetDoubleClickTime()),
            DispatcherPriority.Background, ShowWindowMenu, Dispatcher);
    }

    private void CloseFromWindowIcon(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            e.Handled = true;
            _windowMenuTimer?.Stop();
            Close();
        }
    }

    private void ShowWindowMenu(object? sender, EventArgs e)
    {
        _windowMenuTimer?.Stop();
        if (!IsVisible || _closing)
        {
            return;
        }
        Point screenLocation = TitleBar.PointToScreen(new Point(0, TitleBar.ActualHeight));
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        SystemCommands.ShowSystemMenu(this, new Point(screenLocation.X / dpi.DpiScaleX, screenLocation.Y / dpi.DpiScaleY));
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDoubleClickTime();

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void ToggleWindowState(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
        }
        else
        {
            SystemCommands.MaximizeWindow(this);
        }
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
