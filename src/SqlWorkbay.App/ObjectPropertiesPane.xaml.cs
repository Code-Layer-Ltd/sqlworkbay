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
    private readonly WorkbayServer _server;
    private RunningOperation? _operation;
    private bool _started;
    private bool _closed;

    internal ObjectPropertiesPane(WorkbayServer server, PropertiesTarget target)
    {
        _server = server;
        Target = target;
        InitializeComponent();
        ObjectName.Text = target.Index ?? target.Object?.Name ?? target.Database;
        ConnectionName.Text = target.Object is { } item
            ? $"{server.Name} · {server.Preferences.TargetName} · {server.QualifiedName(item)}"
            : $"{server.Name} · {server.Preferences.TargetName}";
        bool database = target.Object is null;
        bool view = target.Object?.Kind == DatabaseObjectKind.View;
        bool mysql = server.Engine == DatabaseEngine.MySql;
        TablesTab.Visibility = Show(database);
        if (database)
        {
            AddTableStatisticsMenu();
        }
        FilesTab.Visibility = Show(database && !mysql);
        ColumnsTab.Visibility = DefinitionTab.Visibility = Show(view);
        IndexColumnsTab.Visibility = Show(target.Index is not null);
        PartitionIndexSizeColumn.Visibility = PrefixColumn.Visibility = DistinctColumn.Visibility = Show(mysql);
        PartitionReservedColumn.Visibility = PartitionCompressionColumn.Visibility = Show(!mysql);
        CountRowsButton.Visibility = Show(target.IsTable);
        if (target.IsTable)
        {
            InitializeMaintenance();
        }
        if (view)
        {
            Sections.SelectedItem = DefinitionTab;
        }
        UpdateButtons();
    }

    internal PropertiesTarget Target { get; }
    internal event Action<PropertiesTarget>? InspectRequested;
    internal event Action<DatabaseObject>? TableStatisticsRequested;
    private bool Ready => !_closed && _operation is null;

    private async void LoadProperties(object sender, RoutedEventArgs e)
    {
        if (!_started)
        {
            _started = true;
            await RefreshAsync();
        }
    }

    private async void RefreshProperties(object sender, RoutedEventArgs e) => await RefreshAsync();

    private Task RefreshAsync() => ReadAsync("Reading properties…", async token =>
    {
        if (Target.Object is not { } item)
        {
            var database = await _server.ReadDatabasePropertiesAsync(Target.Database, token);
            token.ThrowIfCancellationRequested();
            ShowDatabase(database);
            return;
        }

        var properties = await _server.ReadObjectPropertiesAsync(item, token);
        token.ThrowIfCancellationRequested();
        if (Target.Index is { } indexName)
        {
            var index = properties.Indexes.FirstOrDefault(entry => entry.Name == indexName &&
                (_server.Engine == DatabaseEngine.MySql || (entry.Type == "FULLTEXT") == Target.FullText))
                ?? throw new InvalidOperationException("The index is no longer visible. Refresh its folder in Object Explorer.");
            ShowIndex(index, properties.ReadAt, properties.Note);
        }
        else
        {
            ShowObject(properties);
        }
    });

    private void ShowDatabase(DatabaseProperties database)
    {
        var fields = new List<PropertyRow> { new("Visible tables", database.Tables.Count.ToString("N0")) };
        AddSpace(fields, ObjectSpace.Sum(database.Tables.Select(table => table.Space)), reserved: _server.Engine == DatabaseEngine.SqlServer);
        AddIfPresent(fields, "Default collation", database.Collation);
        if (database.Files.Count > 0)
        {
            fields.Add(new("Files allocated", StorageSizeConverter.Format(database.Files.Sum(file => file.AllocatedBytes))));
            foreach (var group in database.Files.GroupBy(file => file.Type))
            {
                string label = group.Key switch { "ROWS" => "Data files", "LOG" => "Log files", _ => group.Key };
                fields.Add(new($"{label} allocated", StorageSizeConverter.Format(group.Sum(file => file.AllocatedBytes))));
            }
        }

        SummaryGrid.ItemsSource = fields;
        TablesGrid.ItemsSource = database.Tables.OrderByDescending(table => table.Space.TotalBytes)
            .ThenBy(table => table.Object.Schema).ThenBy(table => table.Object.Name).ToArray();
        TableSizeColumn.SortDirection = System.ComponentModel.ListSortDirection.Descending;
        FilesGrid.ItemsSource = database.Files;
        SetSnapshotStatus(database.ReadAt, database.Note);
    }

    private void ShowObject(ObjectProperties properties)
    {
        bool view = Target.Object?.Kind == DatabaseObjectKind.View;
        var fields = new List<PropertyRow> { new("Object type", view ? "View" : "Table") };
        AddIfPresent(fields, "Storage type", properties.StorageEngine);
        AddIfPresent(fields, "Row format", properties.RowFormat);
        AddIfPresent(fields, "Collation", properties.Collation);
        if (!view || properties.Indexes.Count > 0)
        {
            AddSpace(fields, properties.Space, reserved: _server.Engine == DatabaseEngine.SqlServer);
        }
        if (properties.Partitions.Count > 0)
        {
            fields.Add(new("Partitions", properties.Partitions.Count.ToString("N0")));
            var compression = properties.Partitions.Select(partition => partition.Compression).OfType<string>().Distinct().ToArray();
            if (compression.Length > 0)
            {
                fields.Add(new("Compression", string.Join(", ", compression)));
            }
        }

        SummaryGrid.ItemsSource = fields;
        PartitionsTab.Visibility = Show(properties.Partitions.Count > 0);
        PartitionsGrid.ItemsSource = properties.Partitions;
        IndexesTab.Visibility = Show(!view || properties.Indexes.Count > 0);
        IndexesGrid.ItemsSource = properties.Indexes;
        if (Target.IsTable && _server.Engine == DatabaseEngine.SqlServer)
        {
            _maintenanceIndexes = properties.Indexes;
            UpdateMaintenanceIndexes();
        }
        ColumnsGrid.ItemsSource = properties.Columns;
        DefinitionText.Text = properties.Definition ?? "Definition unavailable.";
        SetSnapshotStatus(properties.ReadAt, properties.Note);
    }

    private void ShowIndex(ObjectIndex index, DateTimeOffset readAt, string? note)
    {
        var fields = new List<PropertyRow>
        {
            new("Type", index.Type),
            new("Unique", YesNo(index.IsUnique)),
            new("Primary key", YesNo(index.IsPrimary)),
            new("Index size", StorageSizeConverter.Format(index.SizeBytes))
        };
        if (_server.Engine == DatabaseEngine.SqlServer)
        {
            fields.Add(new("Reserved size", StorageSizeConverter.Format(index.ReservedBytes)));
            fields.Add(new("Disabled", YesNo(index.IsDisabled)));
        }
        if (index.IsVisible is { } visible)
        {
            fields.Add(new("Visible to optimizer", YesNo(visible)));
        }
        if (index.StatisticsUpdated is { } updated)
        {
            fields.Add(new("Statistics updated (server time)", updated.ToString("g", CultureInfo.CurrentCulture)));
        }
        AddIfPresent(fields, "Filter", index.Filter);
        SummaryGrid.ItemsSource = fields;
        IndexColumnsGrid.ItemsSource = index.Columns;
        SetSnapshotStatus(readAt, note);
    }

    private async void CountRows(object sender, RoutedEventArgs e)
    {
        if (!Target.IsTable || Target.Object is not { } table)
        {
            return;
        }
        await ReadAsync("Counting rows…", async token =>
        {
            decimal count = await _server.CountTableRowsAsync(table, token);
            token.ThrowIfCancellationRequested();
            CountText.Text = $"Exact rows · {count:N0} · Counted {DateTime.Now:g}";
            CountText.Visibility = Visibility.Visible;
            SetStatus(null);
        });
    }

    private async Task ReadAsync(string activity, Func<CancellationToken, Task> work)
    {
        if (!Ready || !IsLoaded)
        {
            return;
        }
        var operation = new RunningOperation(canCancel: true);
        _operation = operation;
        UpdateButtons();
        SetStatus(activity);
        try
        {
            await work(operation.Token);
        }
        catch (Exception) when (operation.Token.IsCancellationRequested)
        {
            SetStatus("Cancelled.");
        }
        catch (Exception exception)
        {
            SetStatus(exception.Message);
        }
        finally
        {
            try
            {
                await operation.FinishCancellationAsync();
            }
            catch (AggregateException)
            {
                // The operation has completed and the cancellation source can be released.
            }
            _operation = null;
            UpdateButtons();
            operation.Complete();
        }
    }

    internal async Task CloseAsync()
    {
        _closed = true;
        if (_operation is { } operation)
        {
            operation.Cancel();
            await operation.Completion;
        }
    }

    private void CancelRead(object sender, RoutedEventArgs e)
    {
        _operation?.Cancel();
        UpdateButtons();
    }

    private void ChangeSelection(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        RefreshButton.IsEnabled = CountRowsButton.IsEnabled = MaintenanceActionInput.IsEnabled = Ready;
        MaintenanceIndexInput.IsEnabled = Ready && MaintenanceIndexInput.HasItems;
        RunMaintenanceButton.IsEnabled = Ready && MaintenanceSql.Text.Length > 0;
        InspectTableButton.IsEnabled = Ready && TablesGrid.SelectedItem is TableSpace;
        InspectIndexButton.IsEnabled = Ready && IndexesGrid.SelectedItem is ObjectIndex;
        CancelButton.Visibility = Show(_operation is not null);
        CancelButton.IsEnabled = _operation?.CanCancel == true;
    }

    private void OpenSelectedTable(object sender, RoutedEventArgs e)
    {
        if (Ready && TablesGrid.SelectedItem is TableSpace table)
        {
            InspectRequested?.Invoke(new PropertiesTarget(table.Object.DatabaseName, table.Object));
        }
    }

    private void OpenSelectedIndex(object sender, RoutedEventArgs e)
    {
        if (Ready && Target.Object is { } item && IndexesGrid.SelectedItem is ObjectIndex index)
        {
            InspectRequested?.Invoke(new PropertiesTarget(Target.Database, item, index.Name,
                _server.Engine == DatabaseEngine.SqlServer && index.Type == "FULLTEXT"));
        }
    }

    private void OpenTableRow(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(TablesGrid, e.OriginalSource as DependencyObject) is DataGridRow)
        {
            OpenSelectedTable(sender, e);
        }
    }

    private void OpenIndexRow(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(IndexesGrid, e.OriginalSource as DependencyObject) is DataGridRow)
        {
            OpenSelectedIndex(sender, e);
        }
    }

    private void SetSnapshotStatus(DateTimeOffset readAt, string? note)
    {
        CatalogReadText.Text = $"Catalog read {readAt.ToLocalTime():g}";
        CatalogReadText.Visibility = Visibility.Visible;
        SetStatus(null);
        SourceNote.Text = note ?? "";
        SourceNote.Visibility = Show(note is not null);
    }

    private void SetStatus(string? text)
    {
        StatusText.Text = text ?? "";
        StatusText.Visibility = Show(text is not null);
    }

    private static void AddSpace(List<PropertyRow> fields, ObjectSpace space, bool reserved)
    {
        fields.Add(new("Estimated rows", space.EstimatedRows?.ToString("N0") ?? "Unavailable"));
        fields.Add(new("Data size", StorageSizeConverter.Format(space.DataBytes)));
        fields.Add(new("Index size", StorageSizeConverter.Format(space.IndexBytes)));
        fields.Add(new("Total size", StorageSizeConverter.Format(space.TotalBytes)));
        if (reserved)
        {
            fields.Add(new("Reserved size", StorageSizeConverter.Format(space.ReservedBytes)));
        }
    }

    private static void AddIfPresent(List<PropertyRow> fields, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            fields.Add(new(name, value));
        }
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private static string YesNo(bool value) => value ? "Yes" : "No";
    private sealed record PropertyRow(string Name, string Value);
}

public sealed class StorageSizeConverter : IValueConverter
{
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];

    internal static string Format(decimal? bytes, CultureInfo? culture = null)
    {
        if (bytes is not { } size)
        {
            return "Unavailable";
        }
        int unit = 0;
        while (size >= 1024 && unit < Units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size.ToString(unit == 0 ? "N0" : "#,0.##", culture ?? CultureInfo.CurrentCulture)} {Units[unit]}";
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Format(value as decimal?, culture);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
