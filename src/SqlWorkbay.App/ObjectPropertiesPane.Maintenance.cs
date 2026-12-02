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
    private IReadOnlyList<ObjectIndex> MaintenanceIndexes = [];

    private void InitializeMaintenance()
    {
        MaintenanceTab.Visibility = Visibility.Visible;
        MaintenanceActionInput.ItemsSource = Server.Engine == DatabaseEngine.MySql ? MySqlActions : SqlServerActions;
        MaintenanceActionInput.SelectedItem = StatisticsOption(Server.Engine);
    }

    private static MaintenanceOption StatisticsOption(DatabaseEngine Engine) =>
        Engine == DatabaseEngine.MySql ? AnalyzeTableOption : UpdateStatisticsOption;

    internal static string TableStatisticsMenuHeader(DatabaseEngine Engine) => $"_{StatisticsOption(Engine).Name}…";

    internal void ShowTableStatisticsPreview()
    {
        MaintenanceActionInput.SelectedItem = StatisticsOption(Server.Engine);
        Sections.SelectedItem = MaintenanceTab;
    }

    private void ChangeMaintenanceAction(object Sender, SelectionChangedEventArgs E) => UpdateMaintenanceIndexes();

    private void ChangeMaintenanceIndex(object Sender, SelectionChangedEventArgs E) => UpdateMaintenancePreview();

    private void UpdateMaintenanceIndexes()
    {
        if (MaintenanceActionInput.SelectedItem is not MaintenanceOption Option)
        {
            return;
        }

        MaintenanceIndexRow.Visibility = Show(Option.UsesIndex);
        string? SelectedIndex = MaintenanceIndexInput.SelectedValue as string;
        MaintenanceIndexInput.ItemsSource = Option.UsesIndex
            ? MaintenanceIndexes.Where(Index => SqlServerCatalog.CanMaintainIndex(Index, Option.Rebuild)).ToArray()
            : null;
        MaintenanceIndexInput.SelectedValue = SelectedIndex;
        UpdateMaintenancePreview();
    }

    private void UpdateMaintenancePreview()
    {
        if (MaintenanceActionInput.SelectedItem is not MaintenanceOption Option || Target.Object is not { } Table)
        {
            return;
        }

        var Index = MaintenanceIndexInput.SelectedItem as ObjectIndex;
        bool CanPreview = !Option.UsesIndex || (Index is not null && SqlServerCatalog.CanMaintainIndex(Index, Option.Rebuild));
        MaintenanceActionNote.Text = Option.Note;
        MaintenanceIndexHint.Visibility = Show(Option.UsesIndex && !CanPreview);
        MaintenanceIndexHint.Text = MaintenanceIndexInput.HasItems
            ? "Choose an index to preview the SQL."
            : "No indexes on this table support this action.";
        MaintenanceSql.Text = CanPreview ? WorkbayServer.TableMaintenanceSql(Table, Option.Action, Index) : "";
        AutomationProperties.SetName(RunMaintenanceButton, $"Run {Option.Name}");
        UpdateButtons();
    }

    private async void RunMaintenanceAsync(object Sender, RoutedEventArgs E)
    {
        if (!Ready || !IsLoaded || !Target.IsTable || Target.Object is not { } Table ||
            MaintenanceActionInput.SelectedItem is not MaintenanceOption Option || MaintenanceSql.Text.Length == 0)
        {
            return;
        }

        var Index = Option.UsesIndex ? MaintenanceIndexInput.SelectedItem as ObjectIndex : null;
        MaintenanceOutput.Visibility = Visibility.Collapsed;
        bool Succeeded = false;
        await ReadAsync($"Running {Option.Name}…", async Token =>
        {
            var Result = await Server.RunTableMaintenanceAsync(Table, Option.Action, Index, Token);
            Token.ThrowIfCancellationRequested();
            Succeeded = Result.Succeeded;
            string Outcome = Succeeded ? "completed" : "failed";
            string TargetValue = Index is null ? "" : $" for {Index.Name}";
            MaintenanceOutput.Text = string.Join(Environment.NewLine, Result.Messages.Prepend($"{Option.Name} {Outcome}{TargetValue}."));
            MaintenanceOutput.Visibility = Visibility.Visible;
            SetStatus(null);
        });
        if (Succeeded)
        {
            await RefreshAsync();
        }
    }

    private void AddTableStatisticsMenu()
    {
        var Statistics = new MenuItem { Header = TableStatisticsMenuHeader(Server.Engine) };
        Statistics.Click += OpenTableStatisticsFromRow;
        var Menu = new ContextMenu { Items = { Statistics } };
        Menu.Opened += (_, _) => Statistics.IsEnabled = Ready;
        var RowStyle = new Style(typeof(DataGridRow), TablesGrid.RowStyle);
        RowStyle.Setters.Add(new Setter(ContextMenuService.ContextMenuProperty, Menu));
        TablesGrid.RowStyle = RowStyle;
    }

    private void OpenTableStatisticsFromRow(object Sender, RoutedEventArgs E)
    {
        if (Ready && Sender is MenuItem { Parent: ContextMenu { PlacementTarget: DataGridRow { Item: TableSpace Table } } })
        {
            TableStatisticsRequested?.Invoke(Table.Object);
        }
    }

    private sealed record MaintenanceOption(TableMaintenanceAction Action, string Name, string Note)
    {
        internal bool UsesIndex => Action is TableMaintenanceAction.ReorganizeIndex or TableMaintenanceAction.RebuildIndex;
        internal bool Rebuild => Action == TableMaintenanceAction.RebuildIndex;
    }
}
