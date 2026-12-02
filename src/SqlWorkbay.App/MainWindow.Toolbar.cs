using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private readonly Dictionary<string, FrameworkElement> _toolbarItems = new(StringComparer.Ordinal);

    private void InitializeToolbar()
    {
        foreach (var item in CommandToolbar.Items.OfType<FrameworkElement>())
        {
            _toolbarItems.Add(item.Name, item);
        }
    }

    private void ApplyToolbarLayout()
    {
        var layout = ToolbarLayout.Normalize(_settings.ToolbarButtons);
        for (int index = 0; index < layout.Length; index++)
        {
            var item = _toolbarItems[layout[index].Id];
            item.Visibility = layout[index].Visible ? Visibility.Visible : Visibility.Collapsed;
            int current = CommandToolbar.Items.IndexOf(item);
            if (current != index)
            {
                CommandToolbar.Items.RemoveAt(current);
                CommandToolbar.Items.Insert(index, item);
            }
        }

        Visibility labels = _settings.ToolbarIconsOnly ? Visibility.Collapsed : Visibility.Visible;
        NewQueryToolbarLabel.Visibility = labels;
        ExecuteToolbarLabel.Visibility = labels;
        ExplainToolbarLabel.Visibility = labels;
    }

    private void ShowToolbarOptions(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            CommandToolbar.SetCurrentValue(ToolBar.IsOverflowOpenProperty, false);
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void PopulateToolbarOptions(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        var buttons = (MenuItem)menu.Items[0];
        buttons.Items.Clear();
        foreach (var button in ToolbarLayout.Normalize(_settings.ToolbarButtons))
        {
            var toggle = new MenuItem
            {
                Header = ToolbarLayout.LabelFor(button.Id),
                Tag = button.Id,
                IsCheckable = true,
                IsChecked = button.Visible,
                StaysOpenOnClick = true
            };
            toggle.Checked += ToggleToolbarButton;
            toggle.Unchecked += ToggleToolbarButton;
            buttons.Items.Add(toggle);
        }
        ((MenuItem)menu.Items[2]).IsEnabled = WorkspaceIdle;
    }

    private void ToggleToolbarButton(object sender, RoutedEventArgs e)
    {
        if (!_closing && sender is MenuItem { Tag: string id } toggle)
        {
            var buttons = ToolbarLayout.Normalize(_settings.ToolbarButtons);
            int index = Array.FindIndex(buttons, button => button.Id == id);
            if (index >= 0)
            {
                buttons[index] = buttons[index] with { Visible = toggle.IsChecked };
                ApplySettings(_settings with { ToolbarButtons = buttons });
            }
        }
    }

    private void CustomizeToolbar(object sender, RoutedEventArgs e) => ShowSettings()?.ShowToolbarSettings();

    private void ResetToolbar(object sender, RoutedEventArgs e)
    {
        if (!_closing)
        {
            ApplySettings(_settings with { ToolbarButtons = null, ToolbarIconsOnly = false });
        }
    }

    private void ChangeWordWrap(object sender, RoutedEventArgs e)
    {
        bool enabled = sender switch
        {
            ToggleButton button => button.IsChecked == true,
            MenuItem menu => menu.IsChecked,
            _ => _settings.QueryWordWrap
        };
        if (!_closing && enabled != _settings.QueryWordWrap)
        {
            ApplySettings(_settings with { QueryWordWrap = enabled });
        }
    }

    private void ApplyWordWrap()
    {
        foreach (var query in Queries)
        {
            query.Editor.SetWordWrap(_settings.QueryWordWrap);
        }
        WordWrapButton.IsChecked = _settings.QueryWordWrap;
        WordWrapMenuItem.IsChecked = _settings.QueryWordWrap;
    }
}
