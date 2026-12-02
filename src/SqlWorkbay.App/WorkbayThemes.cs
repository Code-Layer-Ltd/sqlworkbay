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
    private static WorkbayThemeName? Current;
    private static ResourceDictionary? Palette;

    internal static event Action? Changed;

    internal static void Apply(WorkbayThemeName Theme)
    {
        Theme = Enum.IsDefined(Theme) ? Theme : DefaultTheme;
        if (Current == Theme)
        {
            return;
        }

        var Resources = Application.Current.Resources.MergedDictionaries;
        var Next = Theme == WorkbayThemeName.DarkGray ? null : new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/SqlWorkbay;component/{Theme}Theme.xaml")
        };
        if (Next is not null)
        {
            Resources.Add(Next);
        }
        if (Palette is not null)
        {
            Resources.Remove(Palette);
        }
        Palette = Next;
        Current = Theme;
        Changed?.Invoke();
    }
}
