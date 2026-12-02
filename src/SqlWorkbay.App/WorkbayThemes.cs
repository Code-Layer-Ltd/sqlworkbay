using System.Text.Json.Serialization;
using System.Windows;

namespace SqlWorkbay.App;

[JsonConverter(typeof(JsonStringEnumConverter<WorkbayThemeName>))]
internal enum WorkbayThemeName
{
    DarkBlue,
    DarkGray,
    CoolBreeze,
    Sand,
    Sage,
    Lavender,
    Charcoal,
    DarkTeal,
    DarkPlum
}

internal static class WorkbayThemes
{
    // Keep the original enum values so saved DarkGray and CoolBreeze preferences still load.
    internal const WorkbayThemeName DefaultTheme = WorkbayThemeName.CoolBreeze;
    private static WorkbayThemeName? _current;
    private static ResourceDictionary? _palette;

    internal static event Action? Changed;

    internal static void Apply(WorkbayThemeName theme)
    {
        theme = Enum.IsDefined(theme) ? theme : DefaultTheme;
        if (_current == theme)
        {
            return;
        }

        var resources = Application.Current.Resources.MergedDictionaries;
        var next = theme == WorkbayThemeName.DarkGray ? null : new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/SqlWorkbay;component/{theme}Theme.xaml")
        };
        if (next is not null)
        {
            resources.Add(next);
        }
        if (_palette is not null)
        {
            resources.Remove(_palette);
        }
        _palette = next;
        _current = theme;
        Changed?.Invoke();
    }
}
