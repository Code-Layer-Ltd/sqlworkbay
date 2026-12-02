using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal enum SecurityEditorMode { New, Roles, Permissions, Single }

public partial class SecurityChangeDialog : Window
{
    private readonly WorkbayServer _server;
    private readonly string? _database;
    private readonly SecurityEditorMode _mode;
    private readonly SecurityPrincipal? _principal;
    private readonly IReadOnlyList<SecurityPrincipal> _roles;
    private readonly IReadOnlyList<SecurityPrincipal> _logins;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _started;
    private bool _busy;
    private bool _closed;
    private string? _password;

    internal SecurityChangeDialog(WorkbayServer server, string? database, SecurityEditorMode mode, SecurityPrincipal? principal,
        SecurityAction action, IReadOnlyList<SecurityPrincipal> principals, IReadOnlyList<SecurityPrincipal> logins)
    {
        _server = server;
        _database = database;
        _mode = mode;
        _principal = principal;
        _logins = logins;
        _roles = principals.Where(item => (principal is null || item.Name != principal.Name || item.Host != principal.Host) &&
            (IsMySql ? item.Host is not null : item.Kind is SecurityPrincipalKind.ServerRole or SecurityPrincipalKind.DatabaseRole &&
                item.Name != "public")).ToArray();
        InitializeComponent();

        Title = mode switch
        {
            SecurityEditorMode.New => "New User or Role",
            SecurityEditorMode.Roles => "Role Membership",
            SecurityEditorMode.Permissions => "Permissions",
            _ => ActionLabel(action)
        };
        string scope = database is null ? "Server" : $"Database · {database}";
        ContextText.Text = $"{server.Name} · {server.Preferences.TargetName} · {scope}" +
            (principal is null ? "" : $" · {principal.DisplayName}");
        DatabasePicker.ItemsSource = server.DatabaseNodes.Keys.ToArray();
        DatabasePicker.SelectedItem = server.Database;
        ActionPicker.ItemsSource = AvailableActions(action).Select(value => new Choice<SecurityAction>(value, ActionLabel(value))).ToArray();
        ActionPicker.SelectedIndex = 0;
        if (mode == SecurityEditorMode.Permissions)
        {
            TargetPicker.ItemsSource = AvailableScopes().Select(scope => new Choice<SecurityPermissionScope>(scope, ScopeLabel(scope))).ToArray();
            TargetPicker.SelectedIndex = 0;
        }
    }

    private bool IsMySql => _server.Engine == DatabaseEngine.MySql;
    private SecurityAction Action => ((Choice<SecurityAction>)ActionPicker.SelectedItem).Value;
    private SecurityPermissionScope Scope => ((Choice<SecurityPermissionScope>)TargetPicker.SelectedItem).Value;
    private string? TargetDatabase => IsMySql ? DatabasePicker.SelectedItem as string : _database;
    internal SecurityStatement? Statement { get; private set; }

    internal string? TakePassword()
    {
        string? password = _password;
        _password = null;
        return password;
    }

    private async void LoadForm(object sender, RoutedEventArgs e)
    {
        if (_started)
        {
            return;
        }
        _started = true;
        UpdateActionForm();
        if (_mode == SecurityEditorMode.Permissions)
        {
            await LoadPermissionChoicesAsync();
        }
        ActionPicker.Focus();
    }

    private void CloseForm(object? sender, EventArgs e)
    {
        _closed = true;
        PasswordInput.Clear();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void ChangeAction(object sender, SelectionChangedEventArgs e)
    {
        if (_started)
        {
            UpdateActionForm();
        }
    }

    private void UpdateActionForm()
    {
        var action = Action;
        bool newPrincipal = _mode == SecurityEditorMode.New;
        NameRow.Visibility = Show(newPrincipal);
        HostRow.Visibility = Show(newPrincipal && IsMySql);
        bool needsPassword = NeedsPassword(action);
        PasswordRow.Visibility = Show(needsPassword);
        if (!needsPassword)
        {
            PasswordInput.Clear();
        }
        bool useLogin = action == SecurityAction.CreateDatabaseUser;
        bool useRole = action is SecurityAction.AddRole or SecurityAction.RemoveRole;
        RelatedRow.Visibility = Show(useLogin || useRole);
        if (useLogin || useRole)
        {
            RelatedLabel.Content = useLogin ? "_Login" : "_Role";
            RelatedPicker.ItemsSource = useLogin ? _logins : _roles;
        }
        PermissionRows.Visibility = Show(_mode == SecurityEditorMode.Permissions);
        OptionInput.Visibility = Show(action == SecurityAction.Grant || IsMySql && action == SecurityAction.AddRole);
        OptionInput.Content = action == SecurityAction.AddRole ? "With admin option" : "With grant option";
        OptionInput.IsChecked = false;
        FormStatus.Text = "";
    }

    private void ChooseRelated(object sender, SelectionChangedEventArgs e)
    {
        if (_started && Action == SecurityAction.CreateDatabaseUser &&
            RelatedPicker.SelectedItem is SecurityPrincipal login && NameInput.Text.Length == 0)
        {
            NameInput.Text = login.Name;
        }
    }

    private async void ChangePermissionScope(object sender, SelectionChangedEventArgs e)
    {
        if (_started && !_busy && !_closed && _mode == SecurityEditorMode.Permissions)
        {
            await LoadPermissionChoicesAsync();
        }
    }

    private async Task LoadPermissionChoicesAsync()
    {
        var scope = Scope;
        string? database = TargetDatabase;
        bool needsObject = scope is SecurityPermissionScope.Object or SecurityPermissionScope.Column or
            SecurityPermissionScope.Procedure or SecurityPermissionScope.Function;
        DatabaseRow.Visibility = Show(IsMySql && scope != SecurityPermissionScope.Server);
        ObjectRow.Visibility = Show(needsObject);
        ColumnRow.Visibility = Show(scope == SecurityPermissionScope.Column);
        SchemaRow.Visibility = Show(scope == SecurityPermissionScope.Schema);
        await RunFormOperationAsync(async token =>
        {
            SchemaPicker.ItemsSource = ObjectPicker.ItemsSource = ColumnPicker.ItemsSource = PermissionPicker.ItemsSource = null;
            var permissions = await _server.ListPermissionChoicesAsync(_database, scope, token);
            token.ThrowIfCancellationRequested();
            PermissionPicker.ItemsSource = permissions;
            if (database is not null && needsObject)
            {
                var objects = await _server.ListSecurityObjectsAsync(database, scope, token);
                token.ThrowIfCancellationRequested();
                ObjectPicker.ItemsSource = objects.Where(item => scope != SecurityPermissionScope.Column ||
                    item.Kind is DatabaseObjectKind.Table or DatabaseObjectKind.View)
                    .Select(item => new Choice<DatabaseObject>(item, _server.QualifiedName(item))).ToArray();
                if (ObjectPicker.Items.Count == 0)
                {
                    FormStatus.Text = "No visible objects for this target.";
                }
            }
            else if (database is not null && scope == SecurityPermissionScope.Schema)
            {
                SchemaPicker.ItemsSource = await _server.SqlServer!.ListSchemasAsync(database, token);
            }
        });
    }

    private async void ChangePermissionObject(object sender, SelectionChangedEventArgs e)
    {
        if (_started && !_busy && !_closed && Scope == SecurityPermissionScope.Column &&
            ObjectPicker.SelectedItem is Choice<DatabaseObject> item)
        {
            await RunFormOperationAsync(async token =>
            {
                ColumnPicker.ItemsSource = null;
                var columns = await _server.ListSecurityColumnsAsync(item.Value, token);
                token.ThrowIfCancellationRequested();
                ColumnPicker.ItemsSource = columns;
            });
        }
    }

    private async void ReviewChange(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed)
        {
            return;
        }
        await RunFormOperationAsync(async token =>
        {
            var change = CollectChange();
            var statement = await _server.BuildSecurityStatementAsync(_database, change, token);
            token.ThrowIfCancellationRequested();
            Statement = statement;
            SqlPreview.Text = statement.Preview;
            PreviewNote.Text = statement.Note ?? (statement.NeedsPassword
                ? "The password stays hidden in this preview and is sent only when you apply the change."
                : Action == SecurityAction.DropPrincipal ? "Dropping this principal removes its access. Review the target before applying." : "");
            FormPanel.Visibility = ReviewButton.Visibility = Visibility.Collapsed;
            PreviewPanel.Visibility = BackButton.Visibility = ApplyButton.Visibility = Visibility.Visible;
            BackButton.Focus();
        });
    }

    private SecurityChange CollectChange()
    {
        var action = Action;
        SecurityPrincipal principal = _principal ?? new SecurityPrincipal(NameInput.Text, NewPrincipalKind(action),
            IsMySql ? HostInput.Text : null);
        var related = RelatedPicker.SelectedItem as SecurityPrincipal;
        if ((action is SecurityAction.CreateDatabaseUser or SecurityAction.AddRole or SecurityAction.RemoveRole) && related is null)
        {
            throw new InvalidOperationException(action == SecurityAction.CreateDatabaseUser ? "Choose a login." : "Choose a role.");
        }
        if (NeedsPassword(action))
        {
            using var password = PasswordInput.SecurePassword;
            if (password.Length == 0)
            {
                throw new InvalidOperationException("Enter a password.");
            }
            if (!IsMySql && password.Length > 128)
            {
                throw new InvalidOperationException("SQL Server passwords can contain up to 128 characters.");
            }
        }
        SecurityPermissionTarget? target = null;
        string? permission = null;
        if (_mode == SecurityEditorMode.Permissions)
        {
            var scope = Scope;
            var item = (ObjectPicker.SelectedItem as Choice<DatabaseObject>)?.Value;
            var schema = SchemaPicker.SelectedItem as string;
            var column = ColumnPicker.SelectedItem as string;
            if (scope != SecurityPermissionScope.Server && TargetDatabase is null ||
                scope == SecurityPermissionScope.Schema && schema is null ||
                scope is SecurityPermissionScope.Object or SecurityPermissionScope.Procedure or SecurityPermissionScope.Function && item is null ||
                scope == SecurityPermissionScope.Column && (item is null || column is null))
            {
                throw new InvalidOperationException("Choose a target for this permission.");
            }
            permission = PermissionPicker.SelectedItem as string ?? throw new InvalidOperationException("Choose a permission.");
            target = new SecurityPermissionTarget(scope, TargetDatabase, schema, item, column);
        }
        return new SecurityChange(action, principal, related, target, permission, OptionInput.IsChecked == true);
    }

    private async Task RunFormOperationAsync(Func<CancellationToken, Task> work)
    {
        _busy = true;
        FormPanel.IsEnabled = ReviewButton.IsEnabled = false;
        FormStatus.Text = "";
        try
        {
            await work(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
        catch (Exception exception)
        {
            if (!_closed)
            {
                FormStatus.Text = exception.Message;
            }
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                FormPanel.IsEnabled = ReviewButton.IsEnabled = true;
            }
        }
    }

    private void BackToForm(object sender, RoutedEventArgs e)
    {
        Statement = null;
        FormPanel.Visibility = ReviewButton.Visibility = Visibility.Visible;
        PreviewPanel.Visibility = BackButton.Visibility = ApplyButton.Visibility = Visibility.Collapsed;
        ActionPicker.Focus();
    }

    private void ApplyChange(object sender, RoutedEventArgs e)
    {
        if (Statement is { } statement)
        {
            _password = statement.NeedsPassword ? PasswordInput.Password : null;
            DialogResult = true;
        }
    }

    private SecurityAction[] AvailableActions(SecurityAction action) => _mode switch
    {
        SecurityEditorMode.New when IsMySql => [SecurityAction.CreateAccount, SecurityAction.CreateRole],
        SecurityEditorMode.New when _database is null => [SecurityAction.CreateSqlLogin, SecurityAction.CreateWindowsLogin, SecurityAction.CreateRole],
        SecurityEditorMode.New => [SecurityAction.CreateDatabaseUser, SecurityAction.CreateUserWithoutLogin, SecurityAction.CreateRole],
        SecurityEditorMode.Roles when IsMySql => [SecurityAction.AddRole, SecurityAction.RemoveRole, SecurityAction.DefaultAllRoles, SecurityAction.ClearDefaultRoles],
        SecurityEditorMode.Roles => [SecurityAction.AddRole, SecurityAction.RemoveRole],
        SecurityEditorMode.Permissions when IsMySql => [SecurityAction.Grant, SecurityAction.Revoke],
        SecurityEditorMode.Permissions => [SecurityAction.Grant, SecurityAction.Deny, SecurityAction.Revoke],
        _ => [action]
    };

    private SecurityPermissionScope[] AvailableScopes() => IsMySql
        ? [SecurityPermissionScope.Database, SecurityPermissionScope.Object, SecurityPermissionScope.Column,
            SecurityPermissionScope.Procedure, SecurityPermissionScope.Function, SecurityPermissionScope.Server]
        : _database is null ? [SecurityPermissionScope.Server] : [SecurityPermissionScope.Database, SecurityPermissionScope.Schema,
            SecurityPermissionScope.Object, SecurityPermissionScope.Column];

    private SecurityPrincipalKind NewPrincipalKind(SecurityAction action) => action switch
    {
        _ when IsMySql => SecurityPrincipalKind.Account,
        SecurityAction.CreateSqlLogin => SecurityPrincipalKind.SqlLogin,
        SecurityAction.CreateWindowsLogin => SecurityPrincipalKind.WindowsLogin,
        SecurityAction.CreateRole when _database is null => SecurityPrincipalKind.ServerRole,
        SecurityAction.CreateRole => SecurityPrincipalKind.DatabaseRole,
        _ => SecurityPrincipalKind.DatabaseUser
    };

    private string ScopeLabel(SecurityPermissionScope scope) => scope switch
    {
        SecurityPermissionScope.Object when IsMySql => "Table or view",
        SecurityPermissionScope.Server when IsMySql => "Global",
        _ => scope.ToString()
    };

    private string ActionLabel(SecurityAction action) => action switch
    {
        SecurityAction.CreateAccount => "Create account",
        SecurityAction.CreateSqlLogin => "Create SQL login",
        SecurityAction.CreateWindowsLogin => "Create Windows login or group",
        SecurityAction.CreateDatabaseUser => "Create database user for login",
        SecurityAction.CreateUserWithoutLogin => "Create database user without login",
        SecurityAction.CreateRole => "Create role",
        SecurityAction.DropPrincipal => "Drop principal",
        SecurityAction.Disable when IsMySql => "Lock account",
        SecurityAction.Enable when IsMySql => "Unlock account",
        SecurityAction.Disable => "Disable login",
        SecurityAction.Enable => "Enable login",
        SecurityAction.SetPassword => "Set password",
        SecurityAction.AddRole => "Grant a role to this principal",
        SecurityAction.RemoveRole => "Revoke a role from this principal",
        SecurityAction.DefaultAllRoles => "Set all assigned roles as default",
        SecurityAction.ClearDefaultRoles => "Clear default roles",
        _ => action.ToString()
    };

    private static bool NeedsPassword(SecurityAction action) =>
        action is SecurityAction.CreateAccount or SecurityAction.CreateSqlLogin or SecurityAction.SetPassword;

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private sealed record Choice<T>(T Value, string Label);
}
