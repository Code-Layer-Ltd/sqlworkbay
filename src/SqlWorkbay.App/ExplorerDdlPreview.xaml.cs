using System.Windows;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;

namespace SqlWorkbay.App;

public partial class ExplorerDdlPreview : Window
{
    private readonly string ObjectNameField;
    private readonly Func<string, string?>? BuildSql;
    private readonly DatabaseEngine? CreateDatabaseEngine;

    internal ExplorerDdlPreview(string Target, DatabaseEngine Engine)
        : this(Target, "", null, Engine == DatabaseEngine.MySql ? MySqlStatements.CreateDatabase : SqlServerStatements.CreateDatabase, Engine)
    {
    }

    internal ExplorerDdlPreview(string Target, string Name, string? DropSql, Func<string, string?>? BuildSqlArgument,
        DatabaseEngine? CreateDatabaseEngineArgument = null)
    {
        ObjectNameField = Name;
        BuildSql = BuildSqlArgument;
        CreateDatabaseEngine = CreateDatabaseEngineArgument;
        InitializeComponent();
        ObjectName.Text = Target;
        if (BuildSqlArgument is not null)
        {
            bool Create = CreateDatabaseEngineArgument is not null;
            Title = Create ? "New Database" : "Rename Object";
            ApplyButton.Content = Create ? "_Create" : "_Rename";
            NameLabel.Content = Create ? "_Database name" : "_New name";
            NameRow.Visibility = Visibility.Visible;
            NewNameInput.Text = Name;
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
            SqlPreview.Text = DropSql ?? "";
            ActionNote.Text = "Dropping this object is permanent. Review the SQL before continuing.";
            Loaded += (_, _) => CancelButton.Focus();
        }
        ApplyButton.IsEnabled = SqlPreview.Text.Length > 0;
    }

    internal string Sql => SqlPreview.Text;
    internal string NewName => NewNameInput.Text;

    private void UpdatePreview(object Sender, RoutedEventArgs E)
    {
        if (BuildSql is null || SqlPreview is null)
        {
            return;
        }

        string Name = NewNameInput.Text;
        bool SqlServer = CreateDatabaseEngine == DatabaseEngine.SqlServer;
        bool Valid = !string.IsNullOrWhiteSpace(Name) && !Name.Contains('\0') && (SqlServer
            ? Name.Length <= 128
            : Name.Length <= 64 && !Name.EndsWith(' ') && !Name.Any(char.IsSurrogate));
        SqlPreview.Text = Valid && Name != ObjectNameField ? BuildSql(Name) ?? "" : "";
        ApplyButton.IsEnabled = SqlPreview.Text.Length > 0;
        ActionNote.Text = Valid
            ? (Name == ObjectNameField ? "Enter a different name to preview the SQL." : "")
            : (SqlServer ? "Enter a SQL Server name with 1 to 128 characters." :
                "Enter a MySQL name with 1 to 64 characters and no trailing space.");
    }

    private void Confirm(object Sender, RoutedEventArgs E)
    {
        if (SqlPreview.Text.Length > 0)
        {
            DialogResult = true;
        }
    }
}
