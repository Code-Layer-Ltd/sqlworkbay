using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SqlWorkbay.App;

namespace SqlWorkbay.SmokeTests;

internal static partial class WindowChecks
{
    private static void CheckThemeContrast(MainWindow Window, SettingsPane Settings)
    {
        string[] Labels = ["Default", "Light gray", "Sand", "Sage", "Lavender", "Dark Blue", "Charcoal", "Dark Teal", "Dark Plum"];
        var Choices = Settings.ThemeInput.Items.OfType<ComboBoxItem>().ToArray();
        Program.Check(Choices.Select(Item => Item.Content).SequenceEqual(Labels), "All nine theme labels must be available in Appearance.");
        Program.Check(JsonSerializer.Deserialize<WorkbaySettings>("""{"Theme":"DarkGray"}""")?.Theme == WorkbayThemeName.DarkGray &&
            JsonSerializer.Deserialize<WorkbaySettings>("""{"Theme":"CoolBreeze"}""")?.Theme == WorkbayThemes.DefaultTheme,
            "Saved choices must keep working after the theme labels change.");

        var Backgrounds = new HashSet<Color>();
        try
        {
            foreach (var Choice in Choices)
            {
                var Name = (WorkbayThemeName)Choice.Tag;
                WorkbayThemes.Apply(Name);
                Window.UpdateLayout();
                Color Document = ReadColor("DocumentSurface");
                Program.Check(Backgrounds.Add(Document) && ((SolidColorBrush)Settings.Background).Color == Document,
                    $"{Choice.Content} must apply a distinct document background to the open settings tab.");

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

                var Field = Settings.RowLimitInput;
                Check(((SolidColorBrush)Field.Foreground).Color, ((SolidColorBrush)Field.Background).Color, 4.5, "input text");
                Check(((SolidColorBrush)Field.SelectionTextBrush).Color, ((SolidColorBrush)Field.SelectionBrush).Color, 4.5, "selected input text");
                Check(((SolidColorBrush)Field.BorderBrush).Color, Document, 3, "input outline");

                void CheckColors(string[] Foregrounds, string[] Surfaces, double Minimum)
                {
                    foreach (string Foreground in Foregrounds)
                    {
                        foreach (string Surface in Surfaces)
                        {
                            Check(ReadColor(Foreground), ReadColor(Surface), Minimum, $"{Foreground} on {Surface}");
                        }
                    }
                }

                void Check(Color Foreground, Color Background, double Minimum, string Pair)
                {
                    double First = Luminance(Foreground);
                    double Second = Luminance(Background);
                    double Ratio = (Math.Max(First, Second) + 0.05) / (Math.Min(First, Second) + 0.05);
                    Program.Check(Foreground.A == 255 && Background.A == 255 && Ratio >= Minimum,
                        $"{Choice.Content} {Pair} has {Ratio:F2}:1 contrast. It needs {Minimum}:1.");
                }
            }
        }
        finally
        {
            WorkbayThemes.Apply(WorkbayThemes.DefaultTheme);
        }
        Console.WriteLine("PASS all nine theme palettes, text and syntax contrast, input outlines, selections, and focus colors");

        Color ReadColor(string Resource) => Resource == "White" ? Colors.White : ((SolidColorBrush)Window.FindResource(Resource)).Color;
    }

    private static double Luminance(Color ColorArgument) =>
        (0.2126 * Linear(ColorArgument.R)) + (0.7152 * Linear(ColorArgument.G)) + (0.0722 * Linear(ColorArgument.B));

    private static double Linear(byte Channel)
    {
        double Value = Channel / 255.0;
        return Value <= 0.04045 ? Value / 12.92 : Math.Pow((Value + 0.055) / 1.055, 2.4);
    }
}
