using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SqlWorkbay.App;

internal static class ScrollWheel
{
    internal static void Register() =>
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.PreviewMouseWheelEvent,
            new MouseWheelEventHandler((_, e) => HandleShiftWheel(e, Keyboard.Modifiers)));

    internal static void HandleShiftWheel(MouseWheelEventArgs e, ModifierKeys modifiers)
    {
        if ((modifiers & ModifierKeys.Shift) == 0 || e.Delta == 0)
        {
            return;
        }

        // Start at the pointer so a nested viewer with horizontal overflow gets the wheel first.
        for (var element = e.OriginalSource as DependencyObject; element is not null;
            element = element is Visual ? VisualTreeHelper.GetParent(element) : (element as FrameworkContentElement)?.Parent)
        {
            if (element is ScrollViewer { IsEnabled: true, ScrollableWidth: > 0, HorizontalScrollBarVisibility: not ScrollBarVisibility.Disabled } viewer)
            {
                ScrollHorizontally(viewer, e);
                return;
            }
        }
    }

    internal static void ScrollHorizontally(ScrollViewer viewer, MouseWheelEventArgs e)
    {
        viewer.ScrollToHorizontalOffset(viewer.HorizontalOffset - e.Delta);
        e.Handled = true;
    }
}
