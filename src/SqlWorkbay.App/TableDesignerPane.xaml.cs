using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class TableDesignerPane : UserControl
{
    private readonly ITableDesign _design;
    private readonly ObservableCollection<ColumnDraft> _columns;
    private readonly ObservableCollection<IndexDraft> _indexes;

    internal TableDesignerPane(ITableDesign design)
    {
        _design = design;
        _columns = new(design.Columns.Select(column => new ColumnDraft(column, design.ReadColumnParts(column))));
        _indexes = new(design.Indexes.Select(index => new IndexDraft(index)));
        InitializeComponent();
        ApplyEngineFields(design);
        TableTitle.Text = design.IsNewTable ? $"Create table in {design.Table.Schema}" : $"{design.Table.Schema}.{design.Table.Name}";
        if (design.IsNewTable)
        {
            TableNameEntry.Visibility = Visibility.Visible;
            PrimaryKeyColumn.Visibility = Visibility.Visible;
            SqlPreviewGroup.Header = "Proposed CREATE TABLE";
            _columns.Add(new ColumnDraft());
        }
        ColumnsGrid.ItemsSource = _columns;
        ColumnTypeColumn.ItemsSource = design.ColumnTypes.Concat(_columns.Select(column => column.Type))
            .Distinct(StringComparer.Ordinal).ToArray();
        IndexesGrid.ItemsSource = _indexes;
        PrimaryKeyText.Text = design.IsNewTable ? "Choose primary key columns on the Columns tab." : design.PrimaryKey ?? "No primary key";
        UpdateActionLabels();
    }

    private void ApplyEngineFields(ITableDesign design)
    {
        bool sqlServer = design.Table.Database is not null;
        TableNameInput.MaxLength = sqlServer ? 128 : 64;
        ColumnTypeColumn.Header = sqlServer ? "SQL Server type" : "MySQL type";
    }

    internal event Action<string>? OpenQueryRequested;
    internal DatabaseObject Table => _design.Table;
    private bool EditingColumns => DesignTabs.SelectedItem == ColumnsTab;
    private DataGrid CurrentGrid => EditingColumns ? ColumnsGrid : IndexesGrid;

    private void UpdateActions(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, DesignTabs) && IsInitialized)
        {
            UpdateActionLabels();
        }
    }

    private void UpdateActionLabels()
    {
        AddButton.Content = EditingColumns ? "Add Column" : "Add Index";
        DefinitionHint.Text = _design.Table.Database is not null
            ? EditingColumns ? "Size accepts length or precision and scale. Use Attributes for identity, defaults, and collation." :
                "Enter a key list such as ([LastName]) or a key list with INCLUDE and WHERE."
            : EditingColumns ? "Size accepts length, precision and scale, or ENUM and SET values." :
            "Example: (\u0060last_name\u0060, \u0060first_name\u0060)";
    }

    private void AddDraft(object sender, RoutedEventArgs e)
    {
        if (!CommitEdits())
        {
            return;
        }

        object draft;
        if (EditingColumns)
        {
            var column = new ColumnDraft();
            _columns.Add(column);
            draft = column;
        }
        else
        {
            var index = new IndexDraft(null);
            _indexes.Add(index);
            draft = index;
        }
        var grid = CurrentGrid;
        grid.SelectedItem = draft;
        grid.ScrollIntoView(draft);
        grid.Focus();
        grid.CurrentCell = new DataGridCellInfo(draft, grid.Columns[0]);
        grid.BeginEdit();
    }

    private void RemoveDraft(object sender, RoutedEventArgs e)
    {
        if (!CommitEdits())
        {
            return;
        }

        if (CurrentGrid.SelectedItem is ColumnDraft column)
        {
            _columns.Remove(column);
        }
        else if (CurrentGrid.SelectedItem is IndexDraft index)
        {
            _indexes.Remove(index);
        }
        SqlPreview.Clear();
    }

    private void ReviewSql(object sender, RoutedEventArgs e) => BuildPreview();

    private void OpenQuery(object sender, RoutedEventArgs e)
    {
        if (BuildPreview() is { Length: > 0 } sql)
        {
            OpenQueryRequested?.Invoke(sql);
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
            string sql = _design.IsNewTable
                ? _design.BuildCreate(TableNameInput.Text.Trim(), _columns.Select(column => column.BuildDefinition(_design)),
                    _columns.Where(column => column.IsPrimaryKey).Select(column => column.Name), _indexes.Select(index => index.DefinitionModel))
                : BuildAlter();
            ValidationText.Text = sql.Length == 0 ? "There are no pending changes." : "";
            SqlPreview.Text = sql;
            return sql;
        }
        catch (InvalidOperationException exception)
        {
            ValidationText.Text = exception.Message;
            return null;
        }
    }

    private string BuildAlter()
    {
        var columns = _columns.Select(column => (column.Original, (DesignColumn?)column.BuildDefinition(_design)))
            .Concat(_design.Columns.Where(original => !_columns.Any(draft => draft.Original == original))
                .Select(original => ((DesignColumn?)original, (DesignColumn?)null)));
        var indexes = _indexes.Select(index => (index.Original, (DesignIndex?)index.DefinitionModel))
            .Concat(_design.Indexes.Where(original => !_indexes.Any(draft => draft.Original == original))
                .Select(original => ((DesignIndex?)original, (DesignIndex?)null)));
        return _design.BuildAlter(columns, indexes);
    }

    private bool CommitEdits() =>
        ColumnsGrid.CommitEdit(DataGridEditingUnit.Cell, true) && ColumnsGrid.CommitEdit(DataGridEditingUnit.Row, true) &&
        IndexesGrid.CommitEdit(DataGridEditingUnit.Cell, true) && IndexesGrid.CommitEdit(DataGridEditingUnit.Row, true);

    private sealed class ColumnDraft(DesignColumn? original = null, DesignColumnParts? parts = null)
    {
        internal DesignColumn? Original { get; } = original;
        public string Name { get; set; } = original?.Name ?? "";
        public string Type { get; set; } = parts?.Type ?? "INT";
        public string Size { get; set; } = parts?.Size ?? "";
        public bool IsNotNull { get; set; } = parts?.IsNotNull ?? false;
        public string Attributes { get; set; } = parts?.Attributes ?? "";
        public bool IsPrimaryKey { get; set; }

        internal DesignColumn BuildDefinition(ITableDesign design)
        {
            var current = new DesignColumnParts(Type, Size, IsNotNull, Attributes);
            return Original is not null && parts == current ? new(Name, Original.Definition) : design.BuildColumn(Name, current);
        }
    }

    private sealed class IndexDraft(DesignIndex? original)
    {
        internal DesignIndex? Original { get; } = original;
        public string Name { get; set; } = original?.Name ?? "";
        public string Kind { get; set; } = original?.Kind ?? "INDEX";
        public string Definition { get; set; } = original?.Definition ?? "";
        internal DesignIndex DefinitionModel => new(Name, Kind, Definition.Trim());
    }
}
