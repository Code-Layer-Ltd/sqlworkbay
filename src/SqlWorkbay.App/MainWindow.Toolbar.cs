using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private readonly Dictionary<string, FrameworkElement> ToolbarItems = new(StringComparer.Ordinal);

    private void InitializeToolbar()
    {
        foreach (var Item in CommandToolbar.Items.OfType<FrameworkElement>())
        {
            ToolbarItems.Add(Item.Name, Item);
        }
    }

    private void ApplyToolbarLayout()
    {
        var Layout = ToolbarLayout.Normalize(Settings.ToolbarButtons);
        for (int Index = 0; Index < Layout.Length; Index++)
        {
            var Item = ToolbarItems[Layout[Index].Id];
            Item.Visibility = Layout[Index].Visible ? Visibility.Visible : Visibility.Collapsed;
            int Current = CommandToolbar.Items.IndexOf(Item);
            if (Current != Index)
            {
                CommandToolbar.Items.RemoveAt(Current);
                CommandToolbar.Items.Insert(Index, Item);
            }
        }

        Visibility Labels = Settings.ToolbarIconsOnly ? Visibility.Collapsed : Visibility.Visible;
        NewQueryToolbarLabel.Visibility = Labels;
        ExecuteToolbarLabel.Visibility = Labels;
        ExplainToolbarLabel.Visibility = Labels;
    }

    private void ShowToolbarOptions(object Sender, RoutedEventArgs E)
    {
        if (Sender is Button { ContextMenu: { } Menu } ButtonValue)
        {
            CommandToolbar.SetCurrentValue(ToolBar.IsOverflowOpenProperty, false);
            Menu.PlacementTarget = ButtonValue;
            Menu.Placement = PlacementMode.Bottom;
            Menu.IsOpen = true;
        }
    }

    private void PopulateToolbarOptions(object Sender, RoutedEventArgs E)
    {
        var Menu = (ContextMenu)Sender;
        var Buttons = (MenuItem)Menu.Items[0];
        Buttons.Items.Clear();
        foreach (var Button in ToolbarLayout.Normalize(Settings.ToolbarButtons))
        {
            var Toggle = new MenuItem
            {
                Header = ToolbarLayout.LabelFor(Button.Id),
                Tag = Button.Id,
                IsCheckable = true,
                IsChecked = Button.Visible,
                StaysOpenOnClick = true
            };
            Toggle.Checked += ToggleToolbarButton;
            Toggle.Unchecked += ToggleToolbarButton;
            Buttons.Items.Add(Toggle);
        }
        ((MenuItem)Menu.Items[2]).IsEnabled = WorkspaceIdle;
    }

    private void ToggleToolbarButton(object Sender, RoutedEventArgs E)
    {
        if (!IsClosing && Sender is MenuItem { Tag: string Id } Toggle)
        {
            var Buttons = ToolbarLayout.Normalize(Settings.ToolbarButtons);
            int Index = Array.FindIndex(Buttons, Button => Button.Id == Id);
            if (Index >= 0)
            {
                Buttons[Index] = Buttons[Index] with { Visible = Toggle.IsChecked };
                ApplySettings(Settings with { ToolbarButtons = Buttons });
            }
        }
    }

    private void CustomizeToolbar(object Sender, RoutedEventArgs E) => ShowSettings()?.ShowToolbarSettings();

    private void ResetToolbar(object Sender, RoutedEventArgs E)
    {
        if (!IsClosing)
        {
            ApplySettings(Settings with { ToolbarButtons = null, ToolbarIconsOnly = false });
        }
    }

    private void ChangeWordWrap(object Sender, RoutedEventArgs E)
    {
        bool Enabled = Sender switch
        {
            ToggleButton Button => Button.IsChecked == true,
            MenuItem Menu => Menu.IsChecked,
            _ => Settings.QueryWordWrap
        };
        if (!IsClosing && Enabled != Settings.QueryWordWrap)
        {
            ApplySettings(Settings with { QueryWordWrap = Enabled });
        }
    }

    private void ApplyWordWrap()
    {
        foreach (var Query in Queries)
        {
            Query.Editor.SetWordWrap(Settings.QueryWordWrap);
        }
        WordWrapButton.IsChecked = Settings.QueryWordWrap;
        WordWrapMenuItem.IsChecked = Settings.QueryWordWrap;
    }
}
