using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SqlWorkbay.App;

internal static class ScrollWheel
{
    internal static void Register() =>
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.PreviewMouseWheelEvent,
            new MouseWheelEventHandler((_, E) => HandleShiftWheel(E, Keyboard.Modifiers)));

    internal static void HandleShiftWheel(MouseWheelEventArgs E, ModifierKeys Modifiers)
    {
        if ((Modifiers & ModifierKeys.Shift) == 0 || E.Delta == 0)
        {
            return;
        }

        // Start at the pointer so a nested viewer with horizontal overflow gets the wheel first.
        for (var Element = E.OriginalSource as DependencyObject; Element is not null;
            Element = Element is Visual ? VisualTreeHelper.GetParent(Element) : (Element as FrameworkContentElement)?.Parent)
        {
            if (Element is ScrollViewer { IsEnabled: true, ScrollableWidth: > 0, HorizontalScrollBarVisibility: not ScrollBarVisibility.Disabled } Viewer)
            {
                ScrollHorizontally(Viewer, E);
                return;
            }
        }
    }

    internal static void ScrollHorizontally(ScrollViewer Viewer, MouseWheelEventArgs E)
    {
        Viewer.ScrollToHorizontalOffset(Viewer.HorizontalOffset - E.Delta);
        E.Handled = true;
    }
}
