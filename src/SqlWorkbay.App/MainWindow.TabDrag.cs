using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private const string WorkspaceTabDragFormat = "SqlWorkbay.WorkspaceTab";
    private TabItem? TabDragCandidate;
    private Point TabDragOrigin;
    private TabItem? TabBeingDragged;
    private Point? TabDragPosition;
    private FrameworkElement? WorkspaceTabStrip;
    private Border? TabDropIndicator;

    private void StartTrackingTabDrag(object Sender, MouseButtonEventArgs E)
    {
        TabDragCandidate = Sender is Border { Tag: TabItem Tab } && E.ClickCount == 1 &&
            FindAncestor<ButtonBase>(E.OriginalSource as DependencyObject) is null ? Tab : null;
        TabDragOrigin = E.GetPosition(QueryTabs);
    }

    private void StopTrackingTabDrag(object Sender, MouseButtonEventArgs E) => TabDragCandidate = null;

    private void TrackTabDrag(object Sender, MouseEventArgs E)
    {
        if (E.LeftButton != MouseButtonState.Pressed)
        {
            TabDragCandidate = null;
        }
        if (TabDragCandidate is not { } Tab || !WorkspaceTabs.Contains(Tab) || IsClosing)
        {
            return;
        }

        Point Position = E.GetPosition(QueryTabs);
        if (Math.Abs(Position.X - TabDragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(Position.Y - TabDragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        TabDragCandidate = null;
        TabBeingDragged = Tab;
        WorkspaceTabStrip = (FrameworkElement)QueryTabs.Template.FindName("WorkspaceTabStrip", QueryTabs);
        TabDropIndicator = (Border)QueryTabs.Template.FindName("TabDropIndicator", QueryTabs);
        var ScrollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background,
            ScrollDuringTabDrag, Dispatcher);
        double Opacity = Tab.Opacity;
        Tab.SetCurrentValue(OpacityProperty, Opacity * 0.55);
        try
        {
            DragDrop.DoDragDrop(QueryTabs, new DataObject(WorkspaceTabDragFormat, "tab"), DragDropEffects.Move);
        }
        finally
        {
            ScrollTimer.Stop();
            TabDragPosition = null;
            Tab.SetCurrentValue(OpacityProperty, Opacity);
            TabBeingDragged = null;
            HideTabDropIndicator();
            WorkspaceTabStrip = null;
            TabDropIndicator = null;
        }
    }

    private void PreviewTabDragOver(object Sender, DragEventArgs E)
    {
        if (TabBeingDragged is not { } Dragged || WorkspaceTabStrip is not { } Strip)
        {
            return;
        }

        TabDragPosition = E.GetPosition(Strip);
        var Target = GetTabDropTarget(E);
        E.Handled = true;
        bool CanDrop = Target is { } Candidate && IsPinned(Candidate.Tab) == IsPinned(Dragged);
        E.Effects = CanDrop ? DragDropEffects.Move : DragDropEffects.None;
        UpdateTabDropIndicator(Dragged, Strip, Target);
    }

    private void UpdateTabDropIndicator(TabItem Dragged, FrameworkElement Strip, TabDrop? Target)
    {
        if (Target is not { } Drop || GetTabMoveDestination(Dragged, Drop.Tab, Drop.After) < 0)
        {
            HideTabDropIndicator();
            return;
        }

        var Indicator = TabDropIndicator!;
        Rect Viewport = GetWorkspaceTabViewport(Strip);
        double Edge = Drop.After ? Drop.Bounds.Right : Drop.Bounds.Left;
        Canvas.SetLeft(Indicator, Math.Clamp(Edge - (Indicator.Width / 2), Viewport.Left,
            Math.Max(Viewport.Left, Viewport.Right - Indicator.Width)));
        Canvas.SetTop(Indicator, Drop.Bounds.Top + 2);
        Indicator.Height = Math.Max(0, Drop.Bounds.Height - 4);
        Indicator.Visibility = Visibility.Visible;
    }

    private void ScrollDuringTabDrag(object? Sender, EventArgs E)
    {
        if (WorkspaceTabStrip is not { } Strip || TabDragPosition is not { } Pointer ||
            WorkspaceTabScroller is not { ScrollableWidth: > 0 } Scroller)
        {
            return;
        }

        Rect Viewport = GetWorkspaceTabViewport(Strip);
        if (Viewport.Contains(Pointer))
        {
            const double EdgeSize = 24;
            double Offset = Scroller.HorizontalOffset;
            if (Pointer.X < Viewport.Left + EdgeSize && Offset > 0)
            {
                Scroller.ScrollToHorizontalOffset(Offset - EdgeSize);
            }
            else if (Pointer.X > Viewport.Right - EdgeSize && Offset < Scroller.ScrollableWidth)
            {
                Scroller.ScrollToHorizontalOffset(Offset + EdgeSize);
            }
        }
    }

    private void OnTabDragLeave(object Sender, DragEventArgs E)
    {
        if (WorkspaceTabStrip is { } Strip && !new Rect(Strip.RenderSize).Contains(E.GetPosition(Strip)))
        {
            TabDragPosition = null;
            HideTabDropIndicator();
        }
    }

    private void DropWorkspaceTab(object Sender, DragEventArgs E)
    {
        if (TabBeingDragged is { } Tab && GetTabDropTarget(E) is { } Target && IsPinned(Tab) == IsPinned(Target.Tab))
        {
            MoveWorkspaceTab(Tab, Target.Tab, Target.After);
            E.Effects = DragDropEffects.Move;
            E.Handled = true;
        }
        HideTabDropIndicator();
    }

    private TabDrop? GetTabDropTarget(DragEventArgs E) =>
        !IsClosing && WorkspaceTabStrip is { } Strip && E.Data.GetDataPresent(WorkspaceTabDragFormat, autoConvert: false)
            ? GetTabDropTarget(Strip, E.GetPosition(Strip)) : null;

    internal TabDrop? GetTabDropTarget(FrameworkElement Strip, Point Position)
    {
        Rect Viewport = GetWorkspaceTabViewport(Strip);
        if (!Viewport.Contains(Position))
        {
            return null;
        }

        // A drop can land in the gap between tabs or in the open space after a row.
        // In a wrapped strip, pick the row at the pointer before selecting its nearest edge.
        TabDrop? Target = null;
        double BestVertical = double.PositiveInfinity;
        double BestHorizontal = double.PositiveInfinity;
        foreach (var Tab in WorkspaceTabs)
        {
            if (!Tab.IsVisible || Tab.ActualWidth <= 0 || Tab.ActualHeight <= 0)
            {
                continue;
            }

            var Bounds = new Rect(Tab.TranslatePoint(new Point(), Strip), Tab.RenderSize);
            if (!Bounds.IntersectsWith(Viewport))
            {
                continue;
            }
            double Vertical = Math.Abs(Position.Y - Bounds.Top - (Bounds.Height / 2));
            bool After = Position.X >= Bounds.Left + (Bounds.Width / 2);
            double Horizontal = Math.Abs(Position.X - (After ? Bounds.Right : Bounds.Left));
            if (Vertical < BestVertical || (Vertical == BestVertical && Horizontal < BestHorizontal))
            {
                BestVertical = Vertical;
                BestHorizontal = Horizontal;
                Target = new TabDrop(Tab, Bounds, After);
            }
        }
        return Target;
    }

    private int GetTabMoveDestination(TabItem From, TabItem Target, bool InsertAfter)
    {
        int SourceIndex = WorkspaceTabs.IndexOf(From);
        int TargetIndex = WorkspaceTabs.IndexOf(Target);
        if (SourceIndex < 0 || TargetIndex < 0 || IsPinned(From) != IsPinned(Target))
        {
            return -1;
        }
        int InsertionIndex = TargetIndex + (InsertAfter ? 1 : 0);
        int Destination = InsertionIndex > SourceIndex ? InsertionIndex - 1 : InsertionIndex;
        return Destination == SourceIndex ? -1 : Destination;
    }

    internal void MoveWorkspaceTab(TabItem From, TabItem Target, bool InsertAfter)
    {
        int Destination = GetTabMoveDestination(From, Target, InsertAfter);
        if (Destination < 0)
        {
            return;
        }

        MoveTabPreservingSelection(WorkspaceTabs.IndexOf(From), Destination);
        if (From.Content is QueryPane)
        {
            QueueDraftCheckpoint();
        }
    }

    private void HideTabDropIndicator()
    {
        if (TabDropIndicator is { } Indicator)
        {
            Indicator.Visibility = Visibility.Collapsed;
        }
    }

    internal readonly record struct TabDrop(TabItem Tab, Rect Bounds, bool After);
}
