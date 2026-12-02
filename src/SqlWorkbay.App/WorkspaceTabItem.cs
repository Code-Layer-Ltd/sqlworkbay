using System.Windows;
using System.Windows.Controls;

namespace SqlWorkbay.App;

public sealed class WorkspaceTabItem : TabItem
{
    internal WorkbayServer? Server { get; init; }

    public static readonly DependencyProperty IsPinnedProperty =
        DependencyProperty.Register(nameof(IsPinned), typeof(bool), typeof(WorkspaceTabItem));

    public bool IsPinned
    {
        get => (bool)GetValue(IsPinnedProperty);
        internal set => SetValue(IsPinnedProperty, value);
    }
}
