using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal sealed record PropertiesTarget(string Database, DatabaseObject? Object = null, string? Index = null, bool FullText = false)
{
    internal bool IsTable => Object?.Kind == DatabaseObjectKind.Table && Index is null;
}

public partial class ObjectPropertiesPane : UserControl
{
    private readonly WorkbayServer Server;
    private RunningOperation? Operation;
    private bool Started;
    private bool Closed;

    internal ObjectPropertiesPane(WorkbayServer TargetServer, PropertiesTarget TargetArgument)
    {
        Server = TargetServer;
        Target = TargetArgument;
        InitializeComponent();
        ObjectName.Text = TargetArgument.Index ?? TargetArgument.Object?.Name ?? TargetArgument.Database;
        ConnectionName.Text = TargetArgument.Object is { } Item
            ? $"{TargetServer.Name} · {TargetServer.Preferences.TargetName} · {TargetServer.QualifiedName(Item)}"
            : $"{TargetServer.Name} · {TargetServer.Preferences.TargetName}";
        bool Database = TargetArgument.Object is null;
        bool View = TargetArgument.Object?.Kind == DatabaseObjectKind.View;
        TablesTab.Visibility = Show(Database);
        if (Database)
        {
            AddTableStatisticsMenu();
        }
        FilesTab.Visibility = Show(Database && TargetServer.Supports(DatabaseFeatures.DatabaseFiles));
        ColumnsTab.Visibility = DefinitionTab.Visibility = Show(View);
        IndexColumnsTab.Visibility = Show(TargetArgument.Index is not null);
        PartitionIndexSizeColumn.Visibility = PrefixColumn.Visibility = DistinctColumn.Visibility = Show(TargetServer.Supports(DatabaseFeatures.IndexColumnStatistics));
        PartitionReservedColumn.Visibility = PartitionCompressionColumn.Visibility = Show(TargetServer.Supports(DatabaseFeatures.ReservedStorage));
        CountRowsButton.Visibility = Show(TargetArgument.IsTable);
        if (TargetArgument.IsTable)
        {
            InitializeMaintenance();
        }
        if (View)
        {
            Sections.SelectedItem = DefinitionTab;
        }
        UpdateButtons();
    }

    internal PropertiesTarget Target { get; }
    internal event Action<PropertiesTarget>? InspectRequested;
    internal event Action<DatabaseObject>? TableStatisticsRequested;
    private bool Ready => !Closed && Operation is null;

    private async void LoadPropertiesAsync(object Sender, RoutedEventArgs E)
    {
        if (!Started)
        {
            Started = true;
            await RefreshAsync();
        }
    }

    private async void RefreshPropertiesAsync(object Sender, RoutedEventArgs E) => await RefreshAsync();

    private Task RefreshAsync() => ReadAsync("Reading properties…", async Token =>
    {
        if (Target.Object is not { } Item)
        {
            var Database = await Server.Connection.ReadDatabasePropertiesAsync(Target.Database, Token);
            Token.ThrowIfCancellationRequested();
            ShowDatabase(Database);
            return;
        }

        var Properties = await Server.Connection.ReadObjectPropertiesAsync(Item, Token);
        Token.ThrowIfCancellationRequested();
        if (Target.Index is { } IndexName)
        {
            var Index = Properties.Indexes.FirstOrDefault(Entry => Entry.Name == IndexName &&
                (!Server.Supports(DatabaseFeatures.FullTextIndexProperties) || Entry.IsFullText == Target.FullText))
                ?? throw new InvalidOperationException("The index is no longer visible. Refresh its folder in Object Explorer.");
            ShowIndex(Index, Properties.ReadAt, Properties.Note);
        }
        else
        {
            ShowObject(Properties);
        }
    });

    private void ShowDatabase(DatabaseProperties Database)
    {
        var Fields = new List<PropertyRow> { new("Visible tables", Database.Tables.Count.ToString("N0")) };
        AddSpace(Fields, ObjectSpace.Sum(Database.Tables.Select(Table => Table.Space)), Reserved: Server.Supports(DatabaseFeatures.ReservedStorage));
        AddIfPresent(Fields, "Default collation", Database.Collation);
        if (Database.Files.Count > 0)
        {
            Fields.Add(new("Files allocated", StorageSizeConverter.Format(Database.Files.Sum(File => File.AllocatedBytes))));
            foreach (var Group in Database.Files.GroupBy(File => File.AllocationLabel))
            {
                Fields.Add(new($"{Group.Key} allocated", StorageSizeConverter.Format(Group.Sum(File => File.AllocatedBytes))));
            }
        }

        SummaryGrid.ItemsSource = Fields;
        TablesGrid.ItemsSource = Database.Tables.OrderByDescending(Table => Table.Space.TotalBytes)
            .ThenBy(Table => Table.Object.Schema).ThenBy(Table => Table.Object.Name).ToArray();
        TableSizeColumn.SortDirection = System.ComponentModel.ListSortDirection.Descending;
        FilesGrid.ItemsSource = Database.Files;
        SetSnapshotStatus(Database.ReadAt, Database.Note);
    }

    private void ShowObject(ObjectProperties Properties)
    {
        bool View = Target.Object?.Kind == DatabaseObjectKind.View;
        var Fields = new List<PropertyRow> { new("Object type", View ? "View" : "Table") };
        AddIfPresent(Fields, "Storage type", Properties.StorageEngine);
        AddIfPresent(Fields, "Row format", Properties.RowFormat);
        AddIfPresent(Fields, "Collation", Properties.Collation);
        if (!View || Properties.Indexes.Count > 0)
        {
            AddSpace(Fields, Properties.Space, Reserved: Server.Supports(DatabaseFeatures.ReservedStorage));
        }
        if (Properties.Partitions.Count > 0)
        {
            Fields.Add(new("Partitions", Properties.Partitions.Count.ToString("N0")));
            var Compression = Properties.Partitions.Select(Partition => Partition.Compression).OfType<string>().Distinct().ToArray();
            if (Compression.Length > 0)
            {
                Fields.Add(new("Compression", string.Join(", ", Compression)));
            }
        }

        SummaryGrid.ItemsSource = Fields;
        PartitionsTab.Visibility = Show(Properties.Partitions.Count > 0);
        PartitionsGrid.ItemsSource = Properties.Partitions;
        IndexesTab.Visibility = Show(!View || Properties.Indexes.Count > 0);
        IndexesGrid.ItemsSource = Properties.Indexes;
        if (Target.IsTable && Server.Provider.Maintenance?.Any(Option => Option.UsesIndex) == true)
        {
            MaintenanceIndexes = Properties.Indexes;
            UpdateMaintenanceIndexes();
        }
        ColumnsGrid.ItemsSource = Properties.Columns;
        DefinitionText.Text = Properties.Definition ?? "Definition unavailable.";
        SetSnapshotStatus(Properties.ReadAt, Properties.Note);
    }

    private void ShowIndex(ObjectIndex Index, DateTimeOffset ReadAt, string? Note)
    {
        var Fields = new List<PropertyRow>
        {
            new("Type", Index.Type),
            new("Unique", YesNo(Index.IsUnique)),
            new("Primary key", YesNo(Index.IsPrimary)),
            new("Index size", StorageSizeConverter.Format(Index.SizeBytes))
        };
        if (Server.Supports(DatabaseFeatures.ReservedStorage))
        {
            Fields.Add(new("Reserved size", StorageSizeConverter.Format(Index.ReservedBytes)));
            Fields.Add(new("Disabled", YesNo(Index.IsDisabled)));
        }
        if (Index.IsVisible is { } Visible)
        {
            Fields.Add(new("Visible to optimizer", YesNo(Visible)));
        }
        if (Index.StatisticsUpdated is { } Updated)
        {
            Fields.Add(new("Statistics updated (server time)", Updated.ToString("g", CultureInfo.CurrentCulture)));
        }
        AddIfPresent(Fields, "Filter", Index.Filter);
        SummaryGrid.ItemsSource = Fields;
        IndexColumnsGrid.ItemsSource = Index.Columns;
        SetSnapshotStatus(ReadAt, Note);
    }

    private async void CountRowsAsync(object Sender, RoutedEventArgs E)
    {
        if (!Target.IsTable || Target.Object is not { } Table)
        {
            return;
        }
        await ReadAsync("Counting rows…", async Token =>
        {
            decimal Count = await Server.Connection.CountTableRowsAsync(Table, Token);
            Token.ThrowIfCancellationRequested();
            CountText.Text = $"Exact rows · {Count:N0} · Counted {DateTime.Now:g}";
            CountText.Visibility = Visibility.Visible;
            SetStatus(null);
        });
    }

    private async Task ReadAsync(string Activity, Func<CancellationToken, Task> Work)
    {
        if (!Ready || !IsLoaded)
        {
            return;
        }
        var CurrentOperation = new RunningOperation(CanCancelArgument: true);
        Operation = CurrentOperation;
        UpdateButtons();
        SetStatus(Activity);
        try
        {
            await Work(CurrentOperation.Token);
        }
        catch (Exception) when (CurrentOperation.Token.IsCancellationRequested)
        {
            SetStatus("Cancelled.");
        }
        catch (Exception Error)
        {
            SetStatus(Error.Message);
        }
        finally
        {
            try
            {
                await CurrentOperation.FinishCancellationAsync();
            }
            catch (AggregateException)
            {
                // The operation has completed and the cancellation source can be released.
            }
            Operation = null;
            UpdateButtons();
            CurrentOperation.Complete();
        }
    }

    internal async Task CloseAsync()
    {
        Closed = true;
        if (Operation is { } CurrentOperation)
        {
            CurrentOperation.Cancel();
            await CurrentOperation.Completion;
        }
    }

    private void CancelRead(object Sender, RoutedEventArgs E)
    {
        Operation?.Cancel();
        UpdateButtons();
    }

    private void ChangeSelection(object Sender, SelectionChangedEventArgs E) => UpdateButtons();

    private void UpdateButtons()
    {
        RefreshButton.IsEnabled = CountRowsButton.IsEnabled = MaintenanceActionInput.IsEnabled = Ready;
        MaintenanceIndexInput.IsEnabled = Ready && MaintenanceIndexInput.HasItems;
        RunMaintenanceButton.IsEnabled = Ready && MaintenanceSql.Text.Length > 0;
        InspectTableButton.IsEnabled = Ready && TablesGrid.SelectedItem is TableSpace;
        InspectIndexButton.IsEnabled = Ready && IndexesGrid.SelectedItem is ObjectIndex;
        CancelButton.Visibility = Show(Operation is not null);
        CancelButton.IsEnabled = Operation?.CanCancel == true;
    }

    private void OpenSelectedTable(object Sender, RoutedEventArgs E)
    {
        if (Ready && TablesGrid.SelectedItem is TableSpace Table)
        {
            InspectRequested?.Invoke(new PropertiesTarget(Table.Object.DatabaseName, Table.Object));
        }
    }

    private void OpenSelectedIndex(object Sender, RoutedEventArgs E)
    {
        if (Ready && Target.Object is { } Item && IndexesGrid.SelectedItem is ObjectIndex Index)
        {
            InspectRequested?.Invoke(new PropertiesTarget(Target.Database, Item, Index.Name,
                Server.Supports(DatabaseFeatures.FullTextIndexProperties) && Index.IsFullText));
        }
    }

    private void OpenTableRow(object Sender, MouseButtonEventArgs E)
    {
        if (ItemsControl.ContainerFromElement(TablesGrid, E.OriginalSource as DependencyObject) is DataGridRow)
        {
            OpenSelectedTable(Sender, E);
        }
    }

    private void OpenIndexRow(object Sender, MouseButtonEventArgs E)
    {
        if (ItemsControl.ContainerFromElement(IndexesGrid, E.OriginalSource as DependencyObject) is DataGridRow)
        {
            OpenSelectedIndex(Sender, E);
        }
    }

    private void SetSnapshotStatus(DateTimeOffset ReadAt, string? Note)
    {
        CatalogReadText.Text = $"Catalog read {ReadAt.ToLocalTime():g}";
        CatalogReadText.Visibility = Visibility.Visible;
        SetStatus(null);
        SourceNote.Text = Note ?? "";
        SourceNote.Visibility = Show(Note is not null);
    }

    private void SetStatus(string? Text)
    {
        StatusText.Text = Text ?? "";
        StatusText.Visibility = Show(Text is not null);
    }

    private static void AddSpace(List<PropertyRow> Fields, ObjectSpace Space, bool Reserved)
    {
        Fields.Add(new("Estimated rows", Space.EstimatedRows?.ToString("N0") ?? "Unavailable"));
        Fields.Add(new("Data size", StorageSizeConverter.Format(Space.DataBytes)));
        Fields.Add(new("Index size", StorageSizeConverter.Format(Space.IndexBytes)));
        Fields.Add(new("Total size", StorageSizeConverter.Format(Space.TotalBytes)));
        if (Reserved)
        {
            Fields.Add(new("Reserved size", StorageSizeConverter.Format(Space.ReservedBytes)));
        }
    }

    private static void AddIfPresent(List<PropertyRow> Fields, string Name, string? Value)
    {
        if (!string.IsNullOrEmpty(Value))
        {
            Fields.Add(new(Name, Value));
        }
    }

    private static Visibility Show(bool Visible) => Visible ? Visibility.Visible : Visibility.Collapsed;
    private static string YesNo(bool Value) => Value ? "Yes" : "No";
    private sealed record PropertyRow(string Name, string Value);
}

public sealed class StorageSizeConverter : IValueConverter
{
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];

    internal static string Format(decimal? Bytes, CultureInfo? Culture = null)
    {
        if (Bytes is not { } Size)
        {
            return "Unavailable";
        }
        int Unit = 0;
        while (Size >= 1024 && Unit < Units.Length - 1)
        {
            Size /= 1024;
            Unit++;
        }
        return $"{Size.ToString(Unit == 0 ? "N0" : "#,0.##", Culture ?? CultureInfo.CurrentCulture)} {Units[Unit]}";
    }

    public object Convert(object Value, Type TargetType, object Parameter, CultureInfo Culture) => Format(Value as decimal?, Culture);
    public object ConvertBack(object Value, Type TargetType, object Parameter, CultureInfo Culture) => Binding.DoNothing;
}
