using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    public static RoutedUICommand UnpinQueryTabCommand { get; } =
        new("Unpin Tab", nameof(UnpinQueryTabCommand), typeof(MainWindow));

    private int PinnedTabCount => WorkspaceTabs.TakeWhile(IsPinned).Count();

    private static bool IsPinned(TabItem Tab) => Tab is WorkspaceTabItem { IsPinned: true };

    private void OnQueryTabMenuOpened(object Sender, RoutedEventArgs E)
    {
        if (Sender is not ContextMenu { PlacementTarget: FrameworkElement { Tag: TabItem Tab } } Menu)
        {
            return;
        }

        bool IsQuery = Tab.Content is QueryPane;
        bool HavePinned = PinnedTabCount > 0;
        foreach (var Item in Menu.Items.OfType<MenuItem>())
        {
            switch (Item.Name)
            {
                case "CloseTabAction":
                    Item.IsEnabled = CanCloseTabs([Tab]);
                    break;
                case "CloseRightAction":
                    Item.Header = HavePinned ? "Close Unpinned Tabs to the _Right" : "Close All Tabs to the _Right";
                    Item.IsEnabled = CanCloseTabs(TabsToRight(Tab));
                    break;
                case "CloseAllAction":
                    Item.Header = HavePinned ? "Close All _Unpinned Tabs" : "Close _All Tabs";
                    Item.IsEnabled = CanCloseTabs(WorkspaceTabs.Where(Candidate => !IsPinned(Candidate)).ToArray());
                    break;
                case "RenameQueryAction":
                case "PinQueryAction":
                    Item.Visibility = IsQuery ? Visibility.Visible : Visibility.Collapsed;
                    Item.IsEnabled = IsQuery && WorkspaceIdle;
                    if (Item.Name == "PinQueryAction")
                    {
                        Item.Header = IsPinned(Tab) ? "_Unpin Tab" : "_Pin Tab";
                    }
                    break;
            }
        }
        Menu.Items.OfType<Separator>().Single().Visibility = IsQuery ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenameQueryFromMenu(object Sender, RoutedEventArgs E)
    {
        if (!WorkspaceIdle || ContextTab(Sender) is not { Content: QueryPane Query })
        {
            return;
        }

        var Dialog = new QueryTabRenameDialog(Query.DocumentName) { Owner = this };
        if (Dialog.ShowDialog() == true)
        {
            Query.RenameDocument(Dialog.TabName);
        }
    }

    private void TogglePinFromMenu(object Sender, RoutedEventArgs E)
    {
        if (ContextTab(Sender) is { } Tab)
        {
            SetTabPinned(Tab, !IsPinned(Tab));
        }
    }

    private void CanUnpinQueryTab(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = WorkspaceIdle && E.Parameter is WorkspaceTabItem { IsPinned: true };

    private void UnpinQueryTab(object Sender, ExecutedRoutedEventArgs E)
    {
        if (E.Parameter is WorkspaceTabItem Tab)
        {
            SetTabPinned(Tab, false);
        }
    }

    private void SetTabPinned(TabItem Tab, bool Pinned)
    {
        if (!WorkspaceIdle || Tab.Content is not QueryPane Query || Query.IsPinned == Pinned)
        {
            return;
        }

        int Source = WorkspaceTabs.IndexOf(Tab);
        if (Source < 0)
        {
            return;
        }

        int Destination = PinnedTabCount - (Query.IsPinned ? 1 : 0);
        Query.SetPinned(Pinned);
        MoveTabPreservingSelection(Source, Destination);
        CommandManager.InvalidateRequerySuggested();
    }

    private void MoveTabPreservingSelection(int Source, int Destination)
    {
        if (Source == Destination)
        {
            return;
        }

        var Selected = QueryTabs.SelectedItem;
        WorkspaceTabs.Move(Source, Destination);
        QueryTabs.SelectedItem = Selected;
    }
}
