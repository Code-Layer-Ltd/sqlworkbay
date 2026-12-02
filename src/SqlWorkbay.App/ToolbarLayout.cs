namespace SqlWorkbay.App;

internal readonly record struct ToolbarButtonSetting(string Id, bool Visible);

internal static class ToolbarLayout
{
    private static readonly ButtonDefinition[] Defaults =
    [
        new(nameof(MainWindow.ConnectButton), "Connect"),
        new(nameof(MainWindow.DisconnectButton), "Disconnect"),
        new(nameof(MainWindow.NewQueryButton), "New Query"),
        new(nameof(MainWindow.DatabaseToolbarItem), "Server and database"),
        new(nameof(MainWindow.ExecuteButton), "Execute"),
        new(nameof(MainWindow.CancelButton), "Cancel"),
        new(nameof(MainWindow.ExplainButton), "Explain"),
        new(nameof(MainWindow.ToggleResultsButton), "Toggle Results Pane"),
        new(nameof(MainWindow.WordWrapButton), "Word Wrap"),
        new(nameof(MainWindow.QueryHistoryButton), "Query History"),
        new(nameof(MainWindow.OpenSqlButton), "Open Query File", Visible: false),
        new(nameof(MainWindow.SaveSqlButton), "Save Query File", Visible: false),
        new(nameof(MainWindow.SaveSqlAsButton), "Save Query File As", Visible: false),
        new(nameof(MainWindow.CloseTabToolbarButton), "Close Tab", Visible: false)
    ];

    private static readonly Dictionary<string, string> Labels = Defaults.ToDictionary(Button => Button.Id, Button => Button.Label);

    internal static string LabelFor(string Id) => Labels[Id];

    internal static ToolbarButtonSetting[] Normalize(ToolbarButtonSetting[]? Stored)
    {
        var Known = new HashSet<string>(StringComparer.Ordinal);
        var Buttons = new List<ToolbarButtonSetting>(Defaults.Length);
        foreach (var Button in Stored ?? [])
        {
            if (Button.Id is not null && Labels.ContainsKey(Button.Id) && Known.Add(Button.Id))
            {
                Buttons.Add(Button);
            }
        }
        foreach (var Button in Defaults)
        {
            if (Known.Add(Button.Id))
            {
                Buttons.Add(new ToolbarButtonSetting(Button.Id, Button.Visible));
            }
        }
        return Buttons.ToArray();
    }

    private sealed record ButtonDefinition(string Id, string Label, bool Visible = true);
}
