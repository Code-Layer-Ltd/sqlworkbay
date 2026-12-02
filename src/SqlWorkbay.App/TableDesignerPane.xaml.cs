using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class TableDesignerPane : UserControl
{
    private readonly ITableDesign Design;
    private readonly ObservableCollection<ColumnDraft> Columns;
    private readonly ObservableCollection<IndexDraft> Indexes;

    internal TableDesignerPane(ITableDesign DesignArgument)
    {
        Design = DesignArgument;
        Columns = new(DesignArgument.Columns.Select(Column => new ColumnDraft(Column, DesignArgument.ReadColumnParts(Column))));
        Indexes = new(DesignArgument.Indexes.Select(Index => new IndexDraft(Index)));
        InitializeComponent();
        ApplyEngineFields(DesignArgument);
        TableTitle.Text = DesignArgument.IsNewTable ? $"Create table in {DesignArgument.Table.Schema}" : $"{DesignArgument.Table.Schema}.{DesignArgument.Table.Name}";
        if (DesignArgument.IsNewTable)
        {
            TableNameEntry.Visibility = Visibility.Visible;
            PrimaryKeyColumn.Visibility = Visibility.Visible;
            SqlPreviewGroup.Header = "Proposed CREATE TABLE";
            Columns.Add(new ColumnDraft());
        }
        ColumnsGrid.ItemsSource = Columns;
        ColumnTypeColumn.ItemsSource = DesignArgument.ColumnTypes.Concat(Columns.Select(Column => Column.Type))
            .Distinct(StringComparer.Ordinal).ToArray();
        IndexesGrid.ItemsSource = Indexes;
        PrimaryKeyText.Text = DesignArgument.IsNewTable ? "Choose primary key columns on the Columns tab." : DesignArgument.PrimaryKey ?? "No primary key";
        UpdateActionLabels();
    }

    private void ApplyEngineFields(ITableDesign Design)
    {
        bool SqlServer = Design.Table.Database is not null;
        TableNameInput.MaxLength = SqlServer ? 128 : 64;
        ColumnTypeColumn.Header = SqlServer ? "SQL Server type" : "MySQL type";
    }

    internal event Action<string>? OpenQueryRequested;
    internal DatabaseObject Table => Design.Table;
    private bool EditingColumns => DesignTabs.SelectedItem == ColumnsTab;
    private DataGrid CurrentGrid => EditingColumns ? ColumnsGrid : IndexesGrid;

    private void UpdateActions(object Sender, SelectionChangedEventArgs E)
    {
        if (ReferenceEquals(E.Source, DesignTabs) && IsInitialized)
        {
            UpdateActionLabels();
        }
    }

    private void UpdateActionLabels()
    {
        AddButton.Content = EditingColumns ? "Add Column" : "Add Index";
        DefinitionHint.Text = Design.Table.Database is not null
            ? EditingColumns ? "Size accepts length or precision and scale. Use Attributes for identity, defaults, and collation." :
                "Enter a key list such as ([LastName]) or a key list with INCLUDE and WHERE."
            : EditingColumns ? "Size accepts length, precision and scale, or ENUM and SET values." :
            "Example: (\u0060last_name\u0060, \u0060first_name\u0060)";
    }

    private void AddDraft(object Sender, RoutedEventArgs E)
    {
        if (!CommitEdits())
        {
            return;
        }

        object Draft;
        if (EditingColumns)
        {
            var Column = new ColumnDraft();
            Columns.Add(Column);
            Draft = Column;
        }
        else
        {
            var Index = new IndexDraft(null);
            Indexes.Add(Index);
            Draft = Index;
        }
        var Grid = CurrentGrid;
        Grid.SelectedItem = Draft;
        Grid.ScrollIntoView(Draft);
        Grid.Focus();
        Grid.CurrentCell = new DataGridCellInfo(Draft, Grid.Columns[0]);
        Grid.BeginEdit();
    }

    private void RemoveDraft(object Sender, RoutedEventArgs E)
    {
        if (!CommitEdits())
        {
            return;
        }

        if (CurrentGrid.SelectedItem is ColumnDraft Column)
        {
            Columns.Remove(Column);
        }
        else if (CurrentGrid.SelectedItem is IndexDraft Index)
        {
            Indexes.Remove(Index);
        }
        SqlPreview.Clear();
    }

    private void ReviewSql(object Sender, RoutedEventArgs E) => BuildPreview();

    private void OpenQuery(object Sender, RoutedEventArgs E)
    {
        if (BuildPreview() is { Length: > 0 } Sql)
        {
            OpenQueryRequested?.Invoke(Sql);
        }
    }

    private string? BuildPreview()
    {
        SqlPreview.Clear();
        if (!CommitEdits())
        {
            return null;
        }

        try
        {
            string Sql = Design.IsNewTable
                ? Design.BuildCreate(TableNameInput.Text.Trim(), Columns.Select(Column => Column.BuildDefinition(Design)),
                    Columns.Where(Column => Column.IsPrimaryKey).Select(Column => Column.Name), Indexes.Select(Index => Index.DefinitionModel))
                : BuildAlter();
            ValidationText.Text = Sql.Length == 0 ? "There are no pending changes." : "";
            SqlPreview.Text = Sql;
            return Sql;
        }
        catch (InvalidOperationException Exception)
        {
            ValidationText.Text = Exception.Message;
            return null;
        }
    }

    private string BuildAlter()
    {
        var ColumnsValue = Columns.Select(Column => (Column.Original, (DesignColumn?)Column.BuildDefinition(Design)))
            .Concat(Design.Columns.Where(Original => !Columns.Any(Draft => Draft.Original == Original))
                .Select(Original => ((DesignColumn?)Original, (DesignColumn?)null)));
        var IndexesValue = Indexes.Select(Index => (Index.Original, (DesignIndex?)Index.DefinitionModel))
            .Concat(Design.Indexes.Where(Original => !Indexes.Any(Draft => Draft.Original == Original))
                .Select(Original => ((DesignIndex?)Original, (DesignIndex?)null)));
        return Design.BuildAlter(ColumnsValue, IndexesValue);
    }

    private bool CommitEdits() =>
        ColumnsGrid.CommitEdit(DataGridEditingUnit.Cell, true) && ColumnsGrid.CommitEdit(DataGridEditingUnit.Row, true) &&
        IndexesGrid.CommitEdit(DataGridEditingUnit.Cell, true) && IndexesGrid.CommitEdit(DataGridEditingUnit.Row, true);

    private sealed class ColumnDraft(DesignColumn? OriginalArgument = null, DesignColumnParts? Parts = null)
    {
        internal DesignColumn? Original { get; } = OriginalArgument;
        public string Name { get; set; } = OriginalArgument?.Name ?? "";
        public string Type { get; set; } = Parts?.Type ?? "INT";
        public string Size { get; set; } = Parts?.Size ?? "";
        public bool IsNotNull { get; set; } = Parts?.IsNotNull ?? false;
        public string Attributes { get; set; } = Parts?.Attributes ?? "";
        public bool IsPrimaryKey { get; set; }

        internal DesignColumn BuildDefinition(ITableDesign Design)
        {
            var Current = new DesignColumnParts(Type, Size, IsNotNull, Attributes);
            return Original is not null && Parts == Current ? new(Name, Original.Definition) : Design.BuildColumn(Name, Current);
        }
    }

    private sealed class IndexDraft(DesignIndex? OriginalArgument)
    {
        internal DesignIndex? Original { get; } = OriginalArgument;
        public string Name { get; set; } = OriginalArgument?.Name ?? "";
        public string Kind { get; set; } = OriginalArgument?.Kind ?? "INDEX";
        public string Definition { get; set; } = OriginalArgument?.Definition ?? "";
        internal DesignIndex DefinitionModel => new(Name, Kind, Definition.Trim());
    }
}
