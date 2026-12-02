namespace SqlWorkbay.App;

internal sealed record WorkbaySettings
{
    internal const int InitialSelectLimit = 5_000;

    public int DefaultSelectLimit { get; init; } = InitialSelectLimit;
    public bool ConfirmUnsafeUpdates { get; init; } = true;
    public WorkbayThemeName Theme { get; init; } = WorkbayThemes.DefaultTheme;
    public bool RecordQueryHistory { get; init; } = true;
    public bool QueryWordWrap { get; init; }
    public bool WrapWorkspaceTabs { get; init; }
    public ToolbarButtonSetting[]? ToolbarButtons { get; init; }
    public bool ToolbarIconsOnly { get; init; }
}
