using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal enum SecurityEditorMode { New, Roles, Permissions, Single }

public partial class SecurityChangeDialog : Window
{
    private readonly WorkbayServer Server;
    private readonly string? Database;
    private readonly SecurityEditorMode Mode;
    private readonly SecurityPrincipal? Principal;
    private readonly IReadOnlyList<SecurityPrincipal> Roles;
    private readonly IReadOnlyList<SecurityPrincipal> Logins;
    private readonly CancellationTokenSource Lifetime = new();
    private bool Started;
    private bool Busy;
    private bool IsClosed;
    private string? Password;

    internal SecurityChangeDialog(WorkbayServer TargetServer, string? TargetDatabase, SecurityEditorMode ModeArgument, SecurityPrincipal? PrincipalArgument,
        SecurityAction Action, IReadOnlyList<SecurityPrincipal> Principals, IReadOnlyList<SecurityPrincipal> LoginsArgument)
    {
        Server = TargetServer;
        Database = TargetDatabase;
        Mode = ModeArgument;
        Principal = PrincipalArgument;
        Logins = LoginsArgument;
        Roles = Principals.Where(Item => (PrincipalArgument is null || Item.Name != PrincipalArgument.Name || Item.Host != PrincipalArgument.Host) &&
            Options.IsRoleChoice(Item)).ToArray();
        InitializeComponent();

        Title = ModeArgument switch
        {
            SecurityEditorMode.New => "New User or Role",
            SecurityEditorMode.Roles => "Role Membership",
            SecurityEditorMode.Permissions => "Permissions",
            _ => ActionLabel(Action)
        };
        string Scope = TargetDatabase is null ? "Server" : $"Database · {TargetDatabase}";
        ContextText.Text = $"{TargetServer.Name} · {TargetServer.Preferences.TargetName} · {Scope}" +
            (PrincipalArgument is null ? "" : $" · {PrincipalArgument.DisplayName}");
        DatabasePicker.ItemsSource = TargetServer.DatabaseNodes.Keys.ToArray();
        DatabasePicker.SelectedItem = TargetServer.Database;
        ActionPicker.ItemsSource = AvailableActions(Action).Select(Value => new Choice<SecurityAction>(Value, ActionLabel(Value))).ToArray();
        ActionPicker.SelectedIndex = 0;
        if (ModeArgument == SecurityEditorMode.Permissions)
        {
            TargetPicker.ItemsSource = AvailableScopes().Select(Scope => new Choice<SecurityPermissionScope>(Scope, ScopeLabel(Scope))).ToArray();
            TargetPicker.SelectedIndex = 0;
        }
    }

    private SecurityOptions Options => Server.Provider.Security!;
    private SecurityAction Action => ((Choice<SecurityAction>)ActionPicker.SelectedItem).Value;
    private SecurityPermissionScope Scope => ((Choice<SecurityPermissionScope>)TargetPicker.SelectedItem).Value;
    private string? TargetDatabase => Options.ChoosePermissionDatabase ? DatabasePicker.SelectedItem as string : Database;
    internal SecurityStatement? Statement { get; private set; }

    internal string? TakePassword()
    {
        string? PasswordValue = Password;
        Password = null;
        return PasswordValue;
    }

    private async void LoadFormAsync(object Sender, RoutedEventArgs E)
    {
        if (Started)
        {
            return;
        }
        Started = true;
        UpdateActionForm();
        if (Mode == SecurityEditorMode.Permissions)
        {
            await LoadPermissionChoicesAsync();
        }
        ActionPicker.Focus();
    }

    private void CloseForm(object? Sender, EventArgs E)
    {
        IsClosed = true;
        PasswordInput.Clear();
        Lifetime.Cancel();
        Lifetime.Dispose();
    }

    private void ChangeAction(object Sender, SelectionChangedEventArgs E)
    {
        if (Started)
        {
            UpdateActionForm();
        }
    }

    private void UpdateActionForm()
    {
        var ActionValue = Action;
        bool NewPrincipal = Mode == SecurityEditorMode.New;
        NameRow.Visibility = Show(NewPrincipal);
        HostRow.Visibility = Show(NewPrincipal && Options.UsesAccountHost);
        bool NeedsPasswordValue = NeedsPassword(ActionValue);
        PasswordRow.Visibility = Show(NeedsPasswordValue);
        if (!NeedsPasswordValue)
        {
            PasswordInput.Clear();
        }
        bool UseLogin = ActionValue == SecurityAction.CreateDatabaseUser;
        bool UseRole = ActionValue is SecurityAction.AddRole or SecurityAction.RemoveRole;
        RelatedRow.Visibility = Show(UseLogin || UseRole);
        if (UseLogin || UseRole)
        {
            RelatedLabel.Content = UseLogin ? "_Login" : "_Role";
            RelatedPicker.ItemsSource = UseLogin ? Logins : Roles;
        }
        PermissionRows.Visibility = Show(Mode == SecurityEditorMode.Permissions);
        OptionInput.Visibility = Show(ActionValue == SecurityAction.Grant || (Options.SupportsRoleAdminOption && ActionValue == SecurityAction.AddRole));
        OptionInput.Content = ActionValue == SecurityAction.AddRole ? "With admin option" : "With grant option";
        OptionInput.IsChecked = false;
        FormStatus.Text = "";
    }

    private void ChooseRelated(object Sender, SelectionChangedEventArgs E)
    {
        if (Started && Action == SecurityAction.CreateDatabaseUser &&
            RelatedPicker.SelectedItem is SecurityPrincipal Login && NameInput.Text.Length == 0)
        {
            NameInput.Text = Login.Name;
        }
    }

    private async void ChangePermissionScopeAsync(object Sender, SelectionChangedEventArgs E)
    {
        if (Started && !Busy && !IsClosed && Mode == SecurityEditorMode.Permissions)
        {
            await LoadPermissionChoicesAsync();
        }
    }

    private async Task LoadPermissionChoicesAsync()
    {
        var ScopeValue = Scope;
        string? DatabaseValue = TargetDatabase;
        bool NeedsObject = ScopeValue is SecurityPermissionScope.Object or SecurityPermissionScope.Column or
            SecurityPermissionScope.Procedure or SecurityPermissionScope.Function;
        DatabaseRow.Visibility = Show(Options.ChoosePermissionDatabase && ScopeValue != SecurityPermissionScope.Server);
        ObjectRow.Visibility = Show(NeedsObject);
        ColumnRow.Visibility = Show(ScopeValue == SecurityPermissionScope.Column);
        SchemaRow.Visibility = Show(ScopeValue == SecurityPermissionScope.Schema);
        await RunFormOperationAsync(async Token =>
        {
            SchemaPicker.ItemsSource = ObjectPicker.ItemsSource = ColumnPicker.ItemsSource = PermissionPicker.ItemsSource = null;
            var Permissions = await Server.Connection.ListPermissionChoicesAsync(Database, ScopeValue, Token);
            Token.ThrowIfCancellationRequested();
            PermissionPicker.ItemsSource = Permissions;
            if (DatabaseValue is not null && NeedsObject)
            {
                var Objects = await Server.Connection.ListSecurityObjectsAsync(DatabaseValue, ScopeValue, Token);
                Token.ThrowIfCancellationRequested();
                ObjectPicker.ItemsSource = Objects.Where(Item => ScopeValue != SecurityPermissionScope.Column ||
                    Item.Kind is DatabaseObjectKind.Table or DatabaseObjectKind.View)
                    .Select(Item => new Choice<DatabaseObject>(Item, Server.QualifiedName(Item))).ToArray();
                if (ObjectPicker.Items.Count == 0)
                {
                    FormStatus.Text = "No visible objects for this target.";
                }
            }
            else if (DatabaseValue is not null && ScopeValue == SecurityPermissionScope.Schema)
            {
                SchemaPicker.ItemsSource = await Server.Connection.ListSchemasAsync(DatabaseValue, Token);
            }
        });
    }

    private async void ChangePermissionObjectAsync(object Sender, SelectionChangedEventArgs E)
    {
        if (Started && !Busy && !IsClosed && Scope == SecurityPermissionScope.Column &&
            ObjectPicker.SelectedItem is Choice<DatabaseObject> Item)
        {
            await RunFormOperationAsync(async Token =>
            {
                ColumnPicker.ItemsSource = null;
                var Columns = await Server.Connection.ListSecurityColumnsAsync(Item.Value, Token);
                Token.ThrowIfCancellationRequested();
                ColumnPicker.ItemsSource = Columns;
            });
        }
    }

    private async void ReviewChangeAsync(object Sender, RoutedEventArgs E)
    {
        if (Busy || IsClosed)
        {
            return;
        }
        await RunFormOperationAsync(async Token =>
        {
            var Change = CollectChange();
            var StatementValue = await Server.Connection.BuildSecurityStatementAsync(Database, Change, Token);
            Token.ThrowIfCancellationRequested();
            Statement = StatementValue;
            SqlPreview.Text = StatementValue.Preview;
            PreviewNote.Text = StatementValue.Note ?? (StatementValue.NeedsPassword
                ? "The password stays hidden in this preview and is sent only when you apply the change."
                : Action == SecurityAction.DropPrincipal ? "Dropping this principal removes its access. Review the target before applying." : "");
            FormPanel.Visibility = ReviewButton.Visibility = Visibility.Collapsed;
            PreviewPanel.Visibility = BackButton.Visibility = ApplyButton.Visibility = Visibility.Visible;
            BackButton.Focus();
        });
    }

    private SecurityChange CollectChange()
    {
        var ActionValue = Action;
        SecurityPrincipal PrincipalValue = Principal ?? new SecurityPrincipal(NameInput.Text, Options.PrincipalKind(ActionValue, Database),
            Options.UsesAccountHost ? HostInput.Text : null);
        var Related = RelatedPicker.SelectedItem as SecurityPrincipal;
        if ((ActionValue is SecurityAction.CreateDatabaseUser or SecurityAction.AddRole or SecurityAction.RemoveRole) && Related is null)
        {
            throw new InvalidOperationException(ActionValue == SecurityAction.CreateDatabaseUser ? "Choose a login." : "Choose a role.");
        }
        if (NeedsPassword(ActionValue))
        {
            using var Password = PasswordInput.SecurePassword;
            if (Password.Length == 0)
            {
                throw new InvalidOperationException("Enter a password.");
            }
            if (Options.PasswordMaxLength is { } Maximum && Password.Length > Maximum)
            {
                throw new InvalidOperationException($"{Server.Name} passwords can contain up to {Maximum} characters.");
            }
        }
        SecurityPermissionTarget? Target = null;
        string? Permission = null;
        if (Mode == SecurityEditorMode.Permissions)
        {
            var ScopeValue = Scope;
            var Item = (ObjectPicker.SelectedItem as Choice<DatabaseObject>)?.Value;
            var Schema = SchemaPicker.SelectedItem as string;
            var Column = ColumnPicker.SelectedItem as string;
            if ((ScopeValue != SecurityPermissionScope.Server && TargetDatabase is null) ||
                (ScopeValue == SecurityPermissionScope.Schema && Schema is null) ||
                (ScopeValue is SecurityPermissionScope.Object or SecurityPermissionScope.Procedure or SecurityPermissionScope.Function && Item is null) ||
                (ScopeValue == SecurityPermissionScope.Column && (Item is null || Column is null)))
            {
                throw new InvalidOperationException("Choose a target for this permission.");
            }
            Permission = PermissionPicker.SelectedItem as string ?? throw new InvalidOperationException("Choose a permission.");
            Target = new SecurityPermissionTarget(ScopeValue, TargetDatabase, Schema, Item, Column);
        }
        return new SecurityChange(ActionValue, PrincipalValue, Related, Target, Permission, OptionInput.IsChecked == true);
    }

    private async Task RunFormOperationAsync(Func<CancellationToken, Task> Work)
    {
        Busy = true;
        FormPanel.IsEnabled = ReviewButton.IsEnabled = false;
        FormStatus.Text = "";
        try
        {
            await Work(Lifetime.Token);
        }
        catch (OperationCanceledException) when (IsClosed)
        {
        }
        catch (Exception Error)
        {
            if (!IsClosed)
            {
                FormStatus.Text = Error.Message;
            }
        }
        finally
        {
            Busy = false;
            if (!IsClosed)
            {
                FormPanel.IsEnabled = ReviewButton.IsEnabled = true;
            }
        }
    }

    private void BackToForm(object Sender, RoutedEventArgs E)
    {
        Statement = null;
        FormPanel.Visibility = ReviewButton.Visibility = Visibility.Visible;
        PreviewPanel.Visibility = BackButton.Visibility = ApplyButton.Visibility = Visibility.Collapsed;
        ActionPicker.Focus();
    }

    private void ApplyChange(object Sender, RoutedEventArgs E)
    {
        if (Statement is { } StatementValue)
        {
            Password = StatementValue.NeedsPassword ? PasswordInput.Password : null;
            DialogResult = true;
        }
    }

    private SecurityAction[] AvailableActions(SecurityAction Action) => Mode switch
    {
        SecurityEditorMode.New => Options.CreateActions(Database),
        SecurityEditorMode.Roles => Options.RoleActions,
        SecurityEditorMode.Permissions => Options.PermissionActions,
        _ => [Action]
    };

    private SecurityPermissionScope[] AvailableScopes() => Options.PermissionScopes(Database);

    private string ScopeLabel(SecurityPermissionScope Scope) => Options.ScopeLabel(Scope);

    private string ActionLabel(SecurityAction Action) => Action switch
    {
        SecurityAction.CreateAccount => "Create account",
        SecurityAction.CreateSqlLogin => "Create SQL login",
        SecurityAction.CreateWindowsLogin => "Create Windows login or group",
        SecurityAction.CreateDatabaseUser => "Create database user for login",
        SecurityAction.CreateUserWithoutLogin => "Create database user without login",
        SecurityAction.CreateRole => "Create role",
        SecurityAction.DropPrincipal => "Drop principal",
        SecurityAction.Disable => Options.DisableLabel,
        SecurityAction.Enable => Options.EnableLabel,
        SecurityAction.SetPassword => "Set password",
        SecurityAction.AddRole => "Grant a role to this principal",
        SecurityAction.RemoveRole => "Revoke a role from this principal",
        SecurityAction.DefaultAllRoles => "Set all assigned roles as default",
        SecurityAction.ClearDefaultRoles => "Clear default roles",
        _ => Action.ToString()
    };

    private static bool NeedsPassword(SecurityAction Action) =>
        Action is SecurityAction.CreateAccount or SecurityAction.CreateSqlLogin or SecurityAction.SetPassword;

    private static Visibility Show(bool Visible) => Visible ? Visibility.Visible : Visibility.Collapsed;

    private sealed record Choice<T>(T Value, string Label);
}
