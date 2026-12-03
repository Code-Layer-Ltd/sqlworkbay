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
    private DispatcherTimer? WindowMenuTimer;

    protected override void OnSourceInitialized(EventArgs E)
    {
        base.OnSourceInitialized(E);

        // Windows draws the outline and corners in the restored state.
        IntPtr Handle = new WindowInteropHelper(this).Handle;
        uint Corners = DwmRoundCorners;
        uint BorderColor = WindowBorderColor;
        _ = DwmSetWindowAttribute(Handle, DwmWindowCornerPreference, in Corners, sizeof(uint));
        _ = DwmSetWindowAttribute(Handle, DwmBorderColor, in BorderColor, sizeof(uint));
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr Handle, int Attribute, in uint Value, int ValueSize);

    private void OpenNewIssue(object Sender, RoutedEventArgs E) => OpenHelpPage(this, ProjectUrl + "/issues/new");

    private void ShowAbout(object Sender, RoutedEventArgs E)
    {
        var Dialog = new AboutDialog(ProjectUrl) { Owner = this };
        Dialog.ShowDialog();
    }

    internal static void OpenHelpPage(Window Owner, string Url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception Error) when (Error is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(Owner, $"The help page could not open. {Error.Message}", "SQL Workbay Help",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void QueueWindowMenu(object Sender, RoutedEventArgs E)
    {
        WindowMenuTimer?.Stop();
        // The native menu takes over mouse input, so let Windows finish detecting a double-click first.
        WindowMenuTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(GetDoubleClickTime()),
            DispatcherPriority.Background, ShowWindowMenu, Dispatcher);
    }

    private void CloseFromWindowIcon(object Sender, MouseButtonEventArgs E)
    {
        if (E.ChangedButton == MouseButton.Left)
        {
            E.Handled = true;
            WindowMenuTimer?.Stop();
            Close();
        }
    }

    private void ShowWindowMenu(object? Sender, EventArgs E)
    {
        WindowMenuTimer?.Stop();
        if (!IsVisible || IsClosing)
        {
            return;
        }
        Point ScreenLocation = TitleBar.PointToScreen(new Point(0, TitleBar.ActualHeight));
        DpiScale Dpi = VisualTreeHelper.GetDpi(this);
        SystemCommands.ShowSystemMenu(this, new Point(ScreenLocation.X / Dpi.DpiScaleX, ScreenLocation.Y / Dpi.DpiScaleY));
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDoubleClickTime();

    private void MinimizeWindow(object Sender, RoutedEventArgs E) => SystemCommands.MinimizeWindow(this);

    private void ToggleWindowState(object Sender, RoutedEventArgs E)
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

    private void CloseWindow(object Sender, RoutedEventArgs E) => Close();
}
