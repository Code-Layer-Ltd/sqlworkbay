using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class SchemaExportDialog : Window
{
    internal SchemaExportDialog(WorkbayServer Server, string Database, string? Schema, IReadOnlyList<DatabaseObject> Objects)
    {
        InitializeComponent();
        SourceText.Text = $"{Server.Preferences.TargetName} · {Database}" + (Schema is null ? "" : $" · {Schema}");
        ObjectList.ItemsSource = Objects.OrderBy(Item => Item.Kind).ThenBy(Item => Item.Schema, StringComparer.Ordinal)
            .ThenBy(Item => Item.Name, StringComparer.Ordinal)
            .Select(Item => new ObjectChoice(Item, $"{Server.QualifiedName(Item)}  ({KindLabel(Item.Kind)})")).ToArray();
        ObjectList.SelectAll();
    }

    internal DatabaseObject[] SelectedObjects => ObjectList.SelectedItems.Cast<ObjectChoice>().Select(Choice => Choice.Item).ToArray();

    private static string KindLabel(DatabaseObjectKind Kind) => Kind == DatabaseObjectKind.Procedure ? "Stored procedure" : Kind.ToString();

    private void SelectAll(object Sender, RoutedEventArgs E) => ObjectList.SelectAll();
    private void ClearSelection(object Sender, RoutedEventArgs E) => ObjectList.UnselectAll();

    private void UpdateSelection(object Sender, SelectionChangedEventArgs E)
    {
        int Count = ObjectList.SelectedItems.Count;
        SelectionText.Text = $"{Count:N0} selected";
        ExportButton.IsEnabled = Count > 0;
    }

    private void Confirm(object Sender, RoutedEventArgs E)
    {
        if (ObjectList.SelectedItems.Count > 0)
        {
            DialogResult = true;
        }
    }

    private sealed record ObjectChoice(DatabaseObject Item, string Label);
}
