using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SqlWorkbay.Core;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.App;

public partial class ObjectPropertiesPane
{
    private const string StatisticsNote = "Refreshes the optimizer statistics for this table. The server may take locks while it runs.";
    private static readonly MaintenanceOption AnalyzeTableOption = new(TableMaintenanceAction.AnalyzeTable, "Analyze Table", StatisticsNote);
    private static readonly MaintenanceOption UpdateStatisticsOption = new(TableMaintenanceAction.UpdateStatistics, "Update Statistics", StatisticsNote);
    private static readonly MaintenanceOption[] MySqlActions =
    [
        AnalyzeTableOption,
        new(TableMaintenanceAction.OptimizeTable, "Optimize Table",
            "MySQL may rebuild and lock the table to reclaim space. This command is logged for replication by default.")
    ];
    private static readonly MaintenanceOption[] SqlServerActions =
    [
        UpdateStatisticsOption,
        new(TableMaintenanceAction.ReorganizeIndex, "Reorganize Index", "Reorganizes the selected index online."),
        new(TableMaintenanceAction.RebuildIndex, "Rebuild Index",
            "Rebuilds the selected index. It can block access to the table and require extra disk space.")
    ];
    private IReadOnlyList<ObjectIndex> _maintenanceIndexes = [];

    private void InitializeMaintenance()
    {
        MaintenanceTab.Visibility = Visibility.Visible;
        MaintenanceActionInput.ItemsSource = _server.Engine == DatabaseEngine.MySql ? MySqlActions : SqlServerActions;
        MaintenanceActionInput.SelectedItem = StatisticsOption(_server.Engine);
    }

    private static MaintenanceOption StatisticsOption(DatabaseEngine engine) =>
        engine == DatabaseEngine.MySql ? AnalyzeTableOption : UpdateStatisticsOption;

    internal static string TableStatisticsMenuHeader(DatabaseEngine engine) => $"_{StatisticsOption(engine).Name}…";

    internal void ShowTableStatisticsPreview()
    {
        MaintenanceActionInput.SelectedItem = StatisticsOption(_server.Engine);
        Sections.SelectedItem = MaintenanceTab;
    }

    private void ChangeMaintenanceAction(object sender, SelectionChangedEventArgs e) => UpdateMaintenanceIndexes();

    private void ChangeMaintenanceIndex(object sender, SelectionChangedEventArgs e) => UpdateMaintenancePreview();

    private void UpdateMaintenanceIndexes()
    {
        if (MaintenanceActionInput.SelectedItem is not MaintenanceOption option)
        {
            return;
        }

        MaintenanceIndexRow.Visibility = Show(option.UsesIndex);
        string? selectedIndex = MaintenanceIndexInput.SelectedValue as string;
        MaintenanceIndexInput.ItemsSource = option.UsesIndex
            ? _maintenanceIndexes.Where(index => SqlServerCatalog.CanMaintainIndex(index, option.Rebuild)).ToArray()
            : null;
        MaintenanceIndexInput.SelectedValue = selectedIndex;
        UpdateMaintenancePreview();
    }

    private void UpdateMaintenancePreview()
    {
        if (MaintenanceActionInput.SelectedItem is not MaintenanceOption option || Target.Object is not { } table)
        {
            return;
        }

        var index = MaintenanceIndexInput.SelectedItem as ObjectIndex;
        bool canPreview = !option.UsesIndex || index is not null && SqlServerCatalog.CanMaintainIndex(index, option.Rebuild);
        MaintenanceActionNote.Text = option.Note;
        MaintenanceIndexHint.Visibility = Show(option.UsesIndex && !canPreview);
        MaintenanceIndexHint.Text = MaintenanceIndexInput.HasItems
            ? "Choose an index to preview the SQL."
            : "No indexes on this table support this action.";
        MaintenanceSql.Text = canPreview ? WorkbayServer.TableMaintenanceSql(table, option.Action, index) : "";
        AutomationProperties.SetName(RunMaintenanceButton, $"Run {option.Name}");
        UpdateButtons();
    }

    private async void RunMaintenance(object sender, RoutedEventArgs e)
    {
        if (!Ready || !IsLoaded || !Target.IsTable || Target.Object is not { } table ||
            MaintenanceActionInput.SelectedItem is not MaintenanceOption option || MaintenanceSql.Text.Length == 0)
        {
            return;
        }

        var index = option.UsesIndex ? MaintenanceIndexInput.SelectedItem as ObjectIndex : null;
        MaintenanceOutput.Visibility = Visibility.Collapsed;
        bool succeeded = false;
        await ReadAsync($"Running {option.Name}…", async token =>
        {
            var result = await _server.RunTableMaintenanceAsync(table, option.Action, index, token);
            token.ThrowIfCancellationRequested();
            succeeded = result.Succeeded;
            string outcome = succeeded ? "completed" : "failed";
            string target = index is null ? "" : $" for {index.Name}";
            MaintenanceOutput.Text = string.Join(Environment.NewLine, result.Messages.Prepend($"{option.Name} {outcome}{target}."));
            MaintenanceOutput.Visibility = Visibility.Visible;
            SetStatus(null);
        });
        if (succeeded)
        {
            await RefreshAsync();
        }
    }

    private void AddTableStatisticsMenu()
    {
        var statistics = new MenuItem { Header = TableStatisticsMenuHeader(_server.Engine) };
        statistics.Click += OpenTableStatisticsFromRow;
        var menu = new ContextMenu { Items = { statistics } };
        menu.Opened += (_, _) => statistics.IsEnabled = Ready;
        var rowStyle = new Style(typeof(DataGridRow), TablesGrid.RowStyle);
        rowStyle.Setters.Add(new Setter(ContextMenuService.ContextMenuProperty, menu));
        TablesGrid.RowStyle = rowStyle;
    }

    private void OpenTableStatisticsFromRow(object sender, RoutedEventArgs e)
    {
        if (Ready && sender is MenuItem { Parent: ContextMenu { PlacementTarget: DataGridRow { Item: TableSpace table } } })
        {
            TableStatisticsRequested?.Invoke(table.Object);
        }
    }

    private sealed record MaintenanceOption(TableMaintenanceAction Action, string Name, string Note)
    {
        internal bool UsesIndex => Action is TableMaintenanceAction.ReorganizeIndex or TableMaintenanceAction.RebuildIndex;
        internal bool Rebuild => Action == TableMaintenanceAction.RebuildIndex;
    }
}
