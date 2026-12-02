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
        if (WrapWorkspaceTabs || QueryTabs.SelectedItem is not TabItem tab)
        {
            return;
        }

        // A newly selected header may still be waiting for its first layout pass.
        Dispatcher.InvokeAsync(() =>
        {
            if (!WrapWorkspaceTabs && tab.IsLoaded && ReferenceEquals(QueryTabs.SelectedItem, tab))
            {
                tab.BringIntoView();
            }
        }, DispatcherPriority.Loaded);
    }

    private void WorkspaceTabScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender))
        {
            return;
        }

        if (e.ViewportWidthChange != 0)
        {
            RevealSelectedWorkspaceTab();
        }
        if (e.HorizontalChange != 0 && _tabBeingDragged is { } dragged && _workspaceTabStrip is { } strip &&
            _tabDragPosition is { } pointer)
        {
            UpdateTabDropIndicator(dragged, strip, GetTabDropTarget(strip, pointer));
        }
    }

    private void ScrollWorkspaceTabWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer { ScrollableWidth: > 0 } scroller)
        {
            ScrollWheel.ScrollHorizontally(scroller, e);
        }
    }

    private Rect GetWorkspaceTabViewport(FrameworkElement strip) => WorkspaceTabScroller is { ScrollableWidth: > 0 } scroller
        ? new Rect(scroller.TranslatePoint(new Point(), strip), new Size(scroller.ViewportWidth, scroller.ViewportHeight))
        : new Rect(strip.RenderSize);
}
