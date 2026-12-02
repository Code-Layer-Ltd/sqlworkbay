using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand UnpinQueryTabCommand { get; } =
        new("Unpin Tab", nameof(UnpinQueryTabCommand), typeof(MainWindow));

    private int PinnedTabCount => _workspaceTabs.TakeWhile(IsPinned).Count();

    private static bool IsPinned(TabItem tab) => tab is WorkspaceTabItem { IsPinned: true };

    private void OnQueryTabMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { Tag: TabItem tab } } menu)
        {
            return;
        }

        bool isQuery = tab.Content is QueryPane;
        bool havePinned = PinnedTabCount > 0;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Name)
            {
                case "CloseTabAction":
                    item.IsEnabled = CanCloseTabs([tab]);
                    break;
                case "CloseRightAction":
                    item.Header = havePinned ? "Close Unpinned Tabs to the _Right" : "Close All Tabs to the _Right";
                    item.IsEnabled = CanCloseTabs(TabsToRight(tab));
                    break;
                case "CloseAllAction":
                    item.Header = havePinned ? "Close All _Unpinned Tabs" : "Close _All Tabs";
                    item.IsEnabled = CanCloseTabs(_workspaceTabs.Where(candidate => !IsPinned(candidate)).ToArray());
                    break;
                case "RenameQueryAction":
                case "PinQueryAction":
                    item.Visibility = isQuery ? Visibility.Visible : Visibility.Collapsed;
                    item.IsEnabled = isQuery && WorkspaceIdle;
                    if (item.Name == "PinQueryAction")
                    {
                        item.Header = IsPinned(tab) ? "_Unpin Tab" : "_Pin Tab";
                    }
                    break;
            }
        }
        menu.Items.OfType<Separator>().Single().Visibility = isQuery ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenameQueryFromMenu(object sender, RoutedEventArgs e)
    {
        if (!WorkspaceIdle || ContextTab(sender) is not { Content: QueryPane query })
        {
            return;
        }

        var dialog = new QueryTabRenameDialog(query.DocumentName) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            query.RenameDocument(dialog.TabName);
        }
    }

    private void TogglePinFromMenu(object sender, RoutedEventArgs e)
    {
        if (ContextTab(sender) is { } tab)
        {
            SetTabPinned(tab, !IsPinned(tab));
        }
    }

    private void CanUnpinQueryTab(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = WorkspaceIdle && e.Parameter is WorkspaceTabItem { IsPinned: true };

    private void UnpinQueryTab(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Parameter is WorkspaceTabItem tab)
        {
            SetTabPinned(tab, false);
        }
    }

    private void SetTabPinned(TabItem tab, bool pinned)
    {
        if (!WorkspaceIdle || tab.Content is not QueryPane query || query.IsPinned == pinned)
        {
            return;
        }

        int source = _workspaceTabs.IndexOf(tab);
        if (source < 0)
        {
            return;
        }

        int destination = PinnedTabCount - (query.IsPinned ? 1 : 0);
        query.SetPinned(pinned);
        MoveTabPreservingSelection(source, destination);
        CommandManager.InvalidateRequerySuggested();
    }

    private void MoveTabPreservingSelection(int source, int destination)
    {
        if (source == destination)
        {
            return;
        }

        var selected = QueryTabs.SelectedItem;
        _workspaceTabs.Move(source, destination);
        QueryTabs.SelectedItem = selected;
    }
}
