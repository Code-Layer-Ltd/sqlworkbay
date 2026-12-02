using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SqlWorkbay.App;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static void CheckThemeContrast(MainWindow window, SettingsPane settings)
    {
        string[] labels = ["Default", "Light gray", "Sand", "Sage", "Lavender", "Dark Blue", "Charcoal", "Dark Teal", "Dark Plum"];
        var choices = settings.ThemeInput.Items.OfType<ComboBoxItem>().ToArray();
        Program.Check(choices.Select(item => item.Content).SequenceEqual(labels), "All nine theme labels must be available in Appearance.");
        Program.Check(JsonSerializer.Deserialize<WorkbaySettings>("""{"Theme":"DarkGray"}""")?.Theme == WorkbayThemeName.DarkGray &&
            JsonSerializer.Deserialize<WorkbaySettings>("""{"Theme":"CoolBreeze"}""")?.Theme == WorkbayThemes.DefaultTheme,
            "Saved choices must keep working after the theme labels change.");

        var backgrounds = new HashSet<Color>();
        try
        {
            foreach (var choice in choices)
            {
                var name = (WorkbayThemeName)choice.Tag;
                WorkbayThemes.Apply(name);
                window.UpdateLayout();
                Color document = ReadColor("DocumentSurface");
                Program.Check(backgrounds.Add(document) && ((SolidColorBrush)settings.Background).Color == document,
                    $"{choice.Content} must apply a distinct document background to the open settings tab.");

                CheckColors(["Ink", "SecondaryInk", "Accent", "Danger"],
                    ["Surface", "DocumentSurface", "InputSurface", "HeaderSurface", "WorkspaceSurface", "MenuSurface",
                        "ToolbarSurface", "StatusSurface", "AlternateRow", "ActionHover", "ActionPressed", "SelectionSurface", "ExplorerFocusSurface"],
                    4.5);
                CheckColors(["MenuInk"], ["MenuSurface", "MenuHotSurface", "ActionHover", "ActionPressed"], 4.5);
                CheckColors(["StatusInk", "StatusSecondaryInk"], ["StatusSurface"], 4.5);
                CheckColors(["ExplorerFocusInk"], ["ExplorerFocusSurface"], 4.5);
                CheckColors(["PopupInk", "PopupMutedInk"], ["PopupSurface"], 4.5);
                CheckColors(["White"], ["PrimaryFill", "AccentHover", "AccentPressed", "PanelHeader", "CloseHover"], 4.5);
                CheckColors(["SqlKeyword", "SqlFunction", "SqlIdentifier", "SqlString", "SqlNumber", "SqlComment", "SqlVariable"],
                    ["DocumentSurface", "InputSurface", "SelectionSurface"], 4.5);
                CheckColors(["ControlBorder"], ["InputSurface", "Surface", "DocumentSurface", "ToolbarSurface", "HeaderSurface",
                    "ActionHover", "ActionPressed", "SelectionSurface", "ExplorerFocusSurface"], 3);
                CheckColors(["ScrollThumb", "ScrollThumbHover"], ["InputSurface", "DocumentSurface", "Surface", "ActionHover"], 3);
                CheckColors(["FolderInk"], ["DocumentSurface", "ActionHover", "SelectionSurface", "ExplorerFocusSurface"], 3);

                var field = settings.RowLimitInput;
                Check(((SolidColorBrush)field.Foreground).Color, ((SolidColorBrush)field.Background).Color, 4.5, "input text");
                Check(((SolidColorBrush)field.SelectionTextBrush).Color, ((SolidColorBrush)field.SelectionBrush).Color, 4.5, "selected input text");
                Check(((SolidColorBrush)field.BorderBrush).Color, document, 3, "input outline");

                void CheckColors(string[] foregrounds, string[] surfaces, double minimum)
                {
                    foreach (string foreground in foregrounds)
                    {
                        foreach (string surface in surfaces)
                        {
                            Check(ReadColor(foreground), ReadColor(surface), minimum, $"{foreground} on {surface}");
                        }
                    }
                }

                void Check(Color foreground, Color background, double minimum, string pair)
                {
                    double first = Luminance(foreground);
                    double second = Luminance(background);
                    double ratio = (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
                    Program.Check(foreground.A == 255 && background.A == 255 && ratio >= minimum,
                        $"{choice.Content} {pair} has {ratio:F2}:1 contrast. It needs {minimum}:1.");
                }
            }
        }
        finally
        {
            WorkbayThemes.Apply(WorkbayThemes.DefaultTheme);
        }
        Console.WriteLine("PASS all nine theme palettes, text and syntax contrast, input outlines, selections, and focus colors");

        Color ReadColor(string resource) => resource == "White" ? Colors.White : ((SolidColorBrush)window.FindResource(resource)).Color;
    }

    private static double Luminance(Color color) =>
        0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);

    private static double Linear(byte channel)
    {
        double value = channel / 255.0;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }
}
