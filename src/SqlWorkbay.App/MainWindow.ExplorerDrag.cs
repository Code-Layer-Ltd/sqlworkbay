using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private string? ExplorerDragText;
    private Point ExplorerDragOrigin;

    private void StartTrackingExplorerDrag(object Sender, MouseButtonEventArgs E)
    {
        ExplorerDragText = E.ClickCount == 1 && FindAncestor<ButtonBase>(E.OriginalSource as DependencyObject) is null &&
            Sender is FrameworkElement { DataContext: ExplorerNode Node } ? GetExplorerDragText(Node) : null;
        ExplorerDragOrigin = E.GetPosition(this);
    }

    private void StopTrackingExplorerDrag(object Sender, MouseEventArgs E) => ExplorerDragText = null;

    private void TrackExplorerDrag(object Sender, MouseEventArgs E)
    {
        if (E.LeftButton != MouseButtonState.Pressed || IsClosing)
        {
            ExplorerDragText = null;
        }
        if (ExplorerDragText is not { } Text)
        {
            return;
        }

        Point Position = E.GetPosition(this);
        if (Math.Abs(Position.X - ExplorerDragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(Position.Y - ExplorerDragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        ExplorerDragText = null;
        DragDrop.DoDragDrop(ObjectTree, new DataObject(DataFormats.UnicodeText, Text), DragDropEffects.Copy);
    }

    internal static string? GetExplorerDragText(ExplorerNode Node)
    {
        if (Node.Server is not { } Server)
        {
            return null;
        }

        return Node switch
        {
            { Kind: ExplorerNodeKind.Database or ExplorerNodeKind.Schema } => Server.Quote(Node.Name),
            { Kind: ExplorerNodeKind.Table or ExplorerNodeKind.View or ExplorerNodeKind.Routine, Item: { } Item } =>
                Server.QualifiedName(Item),
            { Kind: ExplorerNodeKind.TableMember, Member: { } Member } => Server.Quote(Member.Name),
            _ => null
        };
    }
}
