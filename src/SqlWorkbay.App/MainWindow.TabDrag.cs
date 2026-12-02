using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private const string WorkspaceTabDragFormat = "SqlWorkbay.WorkspaceTab";
    private TabItem? _tabDragCandidate;
    private Point _tabDragOrigin;
    private TabItem? _tabBeingDragged;
    private Point? _tabDragPosition;
    private FrameworkElement? _workspaceTabStrip;
    private Border? _tabDropIndicator;

    private void StartTrackingTabDrag(object sender, MouseButtonEventArgs e)
    {
        _tabDragCandidate = sender is Border { Tag: TabItem tab } && e.ClickCount == 1 &&
            FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) is null ? tab : null;
        _tabDragOrigin = e.GetPosition(QueryTabs);
    }

    private void StopTrackingTabDrag(object sender, MouseButtonEventArgs e) => _tabDragCandidate = null;

    private void TrackTabDrag(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _tabDragCandidate = null;
        }
        if (_tabDragCandidate is not { } tab || !_workspaceTabs.Contains(tab) || _closing)
        {
            return;
        }

        Point position = e.GetPosition(QueryTabs);
        if (Math.Abs(position.X - _tabDragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - _tabDragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _tabDragCandidate = null;
        _tabBeingDragged = tab;
        _workspaceTabStrip = (FrameworkElement)QueryTabs.Template.FindName("WorkspaceTabStrip", QueryTabs);
        _tabDropIndicator = (Border)QueryTabs.Template.FindName("TabDropIndicator", QueryTabs);
        var scrollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background,
            ScrollDuringTabDrag, Dispatcher);
        double opacity = tab.Opacity;
        tab.SetCurrentValue(OpacityProperty, opacity * 0.55);
        try
        {
            DragDrop.DoDragDrop(QueryTabs, new DataObject(WorkspaceTabDragFormat, "tab"), DragDropEffects.Move);
        }
        finally
        {
            scrollTimer.Stop();
            _tabDragPosition = null;
            tab.SetCurrentValue(OpacityProperty, opacity);
            _tabBeingDragged = null;
            HideTabDropIndicator();
            _workspaceTabStrip = null;
            _tabDropIndicator = null;
        }
    }

    private void PreviewTabDragOver(object sender, DragEventArgs e)
    {
        if (_tabBeingDragged is not { } dragged || _workspaceTabStrip is not { } strip)
        {
            return;
        }

        _tabDragPosition = e.GetPosition(strip);
        var target = GetTabDropTarget(e);
        e.Handled = true;
        bool canDrop = target is { } candidate && IsPinned(candidate.Tab) == IsPinned(dragged);
        e.Effects = canDrop ? DragDropEffects.Move : DragDropEffects.None;
        UpdateTabDropIndicator(dragged, strip, target);
    }

    private void UpdateTabDropIndicator(TabItem dragged, FrameworkElement strip, TabDrop? target)
    {
        if (target is not { } drop || GetTabMoveDestination(dragged, drop.Tab, drop.After) < 0)
        {
            HideTabDropIndicator();
            return;
        }

        var indicator = _tabDropIndicator!;
        Rect viewport = GetWorkspaceTabViewport(strip);
        double edge = drop.After ? drop.Bounds.Right : drop.Bounds.Left;
        Canvas.SetLeft(indicator, Math.Clamp(edge - indicator.Width / 2, viewport.Left,
            Math.Max(viewport.Left, viewport.Right - indicator.Width)));
        Canvas.SetTop(indicator, drop.Bounds.Top + 2);
        indicator.Height = Math.Max(0, drop.Bounds.Height - 4);
        indicator.Visibility = Visibility.Visible;
    }

    private void ScrollDuringTabDrag(object? sender, EventArgs e)
    {
        if (_workspaceTabStrip is not { } strip || _tabDragPosition is not { } pointer ||
            WorkspaceTabScroller is not { ScrollableWidth: > 0 } scroller)
        {
            return;
        }

        Rect viewport = GetWorkspaceTabViewport(strip);
        if (viewport.Contains(pointer))
        {
            const double edgeSize = 24;
            double offset = scroller.HorizontalOffset;
            if (pointer.X < viewport.Left + edgeSize && offset > 0)
            {
                scroller.ScrollToHorizontalOffset(offset - edgeSize);
            }
            else if (pointer.X > viewport.Right - edgeSize && offset < scroller.ScrollableWidth)
            {
                scroller.ScrollToHorizontalOffset(offset + edgeSize);
            }
        }
    }

    private void OnTabDragLeave(object sender, DragEventArgs e)
    {
        if (_workspaceTabStrip is { } strip && !new Rect(strip.RenderSize).Contains(e.GetPosition(strip)))
        {
            _tabDragPosition = null;
            HideTabDropIndicator();
        }
    }

    private void DropWorkspaceTab(object sender, DragEventArgs e)
    {
        if (_tabBeingDragged is { } tab && GetTabDropTarget(e) is { } target && IsPinned(tab) == IsPinned(target.Tab))
        {
            MoveWorkspaceTab(tab, target.Tab, target.After);
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }
        HideTabDropIndicator();
    }

    private TabDrop? GetTabDropTarget(DragEventArgs e) =>
        !_closing && _workspaceTabStrip is { } strip && e.Data.GetDataPresent(WorkspaceTabDragFormat, autoConvert: false)
            ? GetTabDropTarget(strip, e.GetPosition(strip)) : null;

    internal TabDrop? GetTabDropTarget(FrameworkElement strip, Point position)
    {
        Rect viewport = GetWorkspaceTabViewport(strip);
        if (!viewport.Contains(position))
        {
            return null;
        }

        // A drop can land in the gap between tabs or in the open space after a row.
        // In a wrapped strip, pick the row at the pointer before selecting its nearest edge.
        TabDrop? target = null;
        double bestVertical = double.PositiveInfinity;
        double bestHorizontal = double.PositiveInfinity;
        foreach (var tab in _workspaceTabs)
        {
            if (!tab.IsVisible || tab.ActualWidth <= 0 || tab.ActualHeight <= 0)
            {
                continue;
            }

            var bounds = new Rect(tab.TranslatePoint(new Point(), strip), tab.RenderSize);
            if (!bounds.IntersectsWith(viewport))
            {
                continue;
            }
            double vertical = Math.Abs(position.Y - bounds.Top - bounds.Height / 2);
            bool after = position.X >= bounds.Left + bounds.Width / 2;
            double horizontal = Math.Abs(position.X - (after ? bounds.Right : bounds.Left));
            if (vertical < bestVertical || vertical == bestVertical && horizontal < bestHorizontal)
            {
                bestVertical = vertical;
                bestHorizontal = horizontal;
                target = new TabDrop(tab, bounds, after);
            }
        }
        return target;
    }

    private int GetTabMoveDestination(TabItem from, TabItem target, bool insertAfter)
    {
        int sourceIndex = _workspaceTabs.IndexOf(from);
        int targetIndex = _workspaceTabs.IndexOf(target);
        if (sourceIndex < 0 || targetIndex < 0 || IsPinned(from) != IsPinned(target))
        {
            return -1;
        }
        int insertionIndex = targetIndex + (insertAfter ? 1 : 0);
        int destination = insertionIndex > sourceIndex ? insertionIndex - 1 : insertionIndex;
        return destination == sourceIndex ? -1 : destination;
    }

    internal void MoveWorkspaceTab(TabItem from, TabItem target, bool insertAfter)
    {
        int destination = GetTabMoveDestination(from, target, insertAfter);
        if (destination < 0)
        {
            return;
        }

        MoveTabPreservingSelection(_workspaceTabs.IndexOf(from), destination);
        if (from.Content is QueryPane)
        {
            QueueDraftCheckpoint();
        }
    }

    private void HideTabDropIndicator()
    {
        if (_tabDropIndicator is { } indicator)
        {
            indicator.Visibility = Visibility.Collapsed;
        }
    }

    internal readonly record struct TabDrop(TabItem Tab, Rect Bounds, bool After);
}
