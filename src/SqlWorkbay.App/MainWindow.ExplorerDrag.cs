using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private string? _explorerDragText;
    private Point _explorerDragOrigin;

    private void StartTrackingExplorerDrag(object sender, MouseButtonEventArgs e)
    {
        _explorerDragText = e.ClickCount == 1 && FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) is null &&
            sender is FrameworkElement { DataContext: ExplorerNode node } ? GetExplorerDragText(node) : null;
        _explorerDragOrigin = e.GetPosition(this);
    }

    private void StopTrackingExplorerDrag(object sender, MouseEventArgs e) => _explorerDragText = null;

    private void TrackExplorerDrag(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _closing)
        {
            _explorerDragText = null;
        }
        if (_explorerDragText is not { } text)
        {
            return;
        }

        Point position = e.GetPosition(this);
        if (Math.Abs(position.X - _explorerDragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - _explorerDragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _explorerDragText = null;
        DragDrop.DoDragDrop(ObjectTree, new DataObject(DataFormats.UnicodeText, text), DragDropEffects.Copy);
    }

    internal static string? GetExplorerDragText(ExplorerNode node)
    {
        if (node.Server is not { } server)
        {
            return null;
        }

        return node switch
        {
            { Kind: ExplorerNodeKind.Database or ExplorerNodeKind.Schema } => server.Quote(node.Name),
            { Kind: ExplorerNodeKind.Table or ExplorerNodeKind.View or ExplorerNodeKind.Routine, Item: { } item } =>
                server.QualifiedName(item),
            { Kind: ExplorerNodeKind.TableMember, Member: { } member } => server.Quote(member.Name),
            _ => null
        };
    }
}
