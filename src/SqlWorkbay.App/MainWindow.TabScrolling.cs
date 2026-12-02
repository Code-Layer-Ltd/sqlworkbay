using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static readonly DependencyProperty WrapWorkspaceTabsProperty = DependencyProperty.Register(
        nameof(WrapWorkspaceTabs), typeof(bool), typeof(MainWindow));

    public bool WrapWorkspaceTabs
    {
        get => (bool)GetValue(WrapWorkspaceTabsProperty);
        private set => SetValue(WrapWorkspaceTabsProperty, value);
    }

    private ScrollViewer? WorkspaceTabScroller => QueryTabs.Template.FindName("WorkspaceTabScroller", QueryTabs) as ScrollViewer;

    private void RevealSelectedWorkspaceTab()
    {
        if (WrapWorkspaceTabs || QueryTabs.SelectedItem is not TabItem Tab)
        {
            return;
        }

        // A newly selected header may still be waiting for its first layout pass.
        Dispatcher.InvokeAsync(() =>
        {
            if (!WrapWorkspaceTabs && Tab.IsLoaded && ReferenceEquals(QueryTabs.SelectedItem, Tab))
            {
                Tab.BringIntoView();
            }
        }, DispatcherPriority.Loaded);
    }

    private void WorkspaceTabScrollChanged(object Sender, ScrollChangedEventArgs E)
    {
        if (!ReferenceEquals(E.OriginalSource, Sender))
        {
            return;
        }

        if (E.ViewportWidthChange != 0)
        {
            RevealSelectedWorkspaceTab();
        }
        if (E.HorizontalChange != 0 && TabBeingDragged is { } Dragged && WorkspaceTabStrip is { } Strip &&
            TabDragPosition is { } Pointer)
        {
            UpdateTabDropIndicator(Dragged, Strip, GetTabDropTarget(Strip, Pointer));
        }
    }

    private void ScrollWorkspaceTabWheel(object Sender, MouseWheelEventArgs E)
    {
        if (Sender is ScrollViewer { ScrollableWidth: > 0 } Scroller)
        {
            ScrollWheel.ScrollHorizontally(Scroller, E);
        }
    }

    private Rect GetWorkspaceTabViewport(FrameworkElement Strip) => WorkspaceTabScroller is { ScrollableWidth: > 0 } Scroller
        ? new Rect(Scroller.TranslatePoint(new Point(), Strip), new Size(Scroller.ViewportWidth, Scroller.ViewportHeight))
        : new Rect(Strip.RenderSize);
}
