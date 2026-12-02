using System.Windows;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.App;

public partial class ExplorerDdlPreview : Window
{
    private readonly string _name;
    private readonly Func<string, string?>? _buildSql;
    private readonly DatabaseEngine? _createDatabaseEngine;

    internal ExplorerDdlPreview(string target, DatabaseEngine engine)
        : this(target, "", null, engine == DatabaseEngine.MySql ? MySqlStatements.CreateDatabase : SqlServerStatements.CreateDatabase, engine)
    {
    }

    internal ExplorerDdlPreview(string target, string name, string? dropSql, Func<string, string?>? buildSql,
        DatabaseEngine? createDatabaseEngine = null)
    {
        _name = name;
        _buildSql = buildSql;
        _createDatabaseEngine = createDatabaseEngine;
        InitializeComponent();
        ObjectName.Text = target;
        if (buildSql is not null)
        {
            bool create = createDatabaseEngine is not null;
            Title = create ? "New Database" : "Rename Object";
            ApplyButton.Content = create ? "_Create" : "_Rename";
            NameLabel.Content = create ? "_Database name" : "_New name";
            NameRow.Visibility = Visibility.Visible;
            NewNameInput.Text = name;
            Loaded += (_, _) =>
            {
                NewNameInput.Focus();
                NewNameInput.SelectAll();
            };
        }
        else
        {
            Title = "Drop Object";
            ApplyButton.Content = "_Drop";
            ApplyButton.SetResourceReference(ForegroundProperty, "Danger");
            SqlPreview.Text = dropSql ?? "";
            ActionNote.Text = "Dropping this object is permanent. Review the SQL before continuing.";
            Loaded += (_, _) => CancelButton.Focus();
        }
        ApplyButton.IsEnabled = SqlPreview.Text.Length > 0;
    }

    internal string Sql => SqlPreview.Text;
    internal string NewName => NewNameInput.Text;

    private void UpdatePreview(object sender, RoutedEventArgs e)
    {
        if (_buildSql is null || SqlPreview is null)
        {
            return;
        }

        string name = NewNameInput.Text;
        bool sqlServer = _createDatabaseEngine == DatabaseEngine.SqlServer;
        bool valid = !string.IsNullOrWhiteSpace(name) && !name.Contains('\0') && (sqlServer
            ? name.Length <= 128
            : name.Length <= 64 && !name.EndsWith(' ') && !name.Any(char.IsSurrogate));
        SqlPreview.Text = valid && name != _name ? _buildSql(name) ?? "" : "";
        ApplyButton.IsEnabled = SqlPreview.Text.Length > 0;
        ActionNote.Text = valid
            ? (name == _name ? "Enter a different name to preview the SQL." : "")
            : (sqlServer ? "Enter a SQL Server name with 1 to 128 characters." :
                "Enter a MySQL name with 1 to 64 characters and no trailing space.");
    }

    private void Confirm(object sender, RoutedEventArgs e)
    {
        if (SqlPreview.Text.Length > 0)
        {
            DialogResult = true;
        }
    }
}
