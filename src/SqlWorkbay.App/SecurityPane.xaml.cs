using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class SecurityPane : UserControl
{
    private readonly WorkbayServer _server;
    private SecurityPrincipals? _principals;
    private RunningOperation? _operation;
    private bool _started;
    private bool _closed;
    private bool _settingScope;

    internal SecurityPane(WorkbayServer server, string? database)
    {
        _server = server;
        InitializeComponent();
        SetScopes(database);
        if (IsMySql)
        {
            ScopePicker.Visibility = ScopeLabel.Visibility = Visibility.Collapsed;
            TargetColumn.Visibility = StateColumn.Visibility = GrantorColumn.Visibility = Visibility.Collapsed;
            PermissionColumn.Header = "Grant statement";
        }
        else
        {
            OptionsColumn.Visibility = Visibility.Collapsed;
        }
        UpdateButtons();
    }

    private bool IsMySql => _server.Engine == DatabaseEngine.MySql;
    internal string? Database => (ScopePicker.SelectedItem as ScopeChoice)?.Database;
    private SecurityPrincipal? Selected => PrincipalsGrid.SelectedItem as SecurityPrincipal;

    private async void LoadSecurity(object sender, RoutedEventArgs e)
    {
        if (!_started)
        {
            _started = true;
            await RefreshAsync();
        }
    }

    private void SetScopes(string? database)
    {
        ScopeChoice[] choices = [new("Server", null), .. _server.DatabaseNodes.Keys
            .Select(name => new ScopeChoice($"Database · {name}", name))];
        _settingScope = true;
        ScopePicker.ItemsSource = choices;
        ScopePicker.SelectedItem = choices.FirstOrDefault(choice => choice.Database == database) ?? choices[0];
        _settingScope = false;
    }

    internal async Task SelectDatabaseAsync(string database)
    {
        if (IsMySql || _closed || _operation is not null || Database == database)
        {
            return;
        }
        SetScopes(database);
        if (_started)
        {
            ClearPrincipalList();
            await RefreshAsync();
        }
    }

    private async void ChangeScope(object sender, SelectionChangedEventArgs e)
    {
        if (_started && !_settingScope && !_closed && _operation is null)
        {
            ClearPrincipalList();
            await RefreshAsync();
        }
    }

    private async void RefreshSecurity(object sender, RoutedEventArgs e)
    {
        if (_operation is null && !_closed)
        {
            string? database = Database;
            SetScopes(database);
            if (Database != database)
            {
                ClearPrincipalList();
            }
            await RefreshAsync();
        }
    }

    private Task RefreshAsync() => RunAsync("Reading users and roles…", canCancel: true,
        token => RefreshSnapshotAsync(Database, Selected, token));

    private async Task RefreshSnapshotAsync(string? database, SecurityPrincipal? selected, CancellationToken token)
    {
        var principals = await _server.ListSecurityPrincipalsAsync(database, token);
        token.ThrowIfCancellationRequested();
        if (_closed)
        {
            return;
        }
        _principals = principals;
        PrincipalsGrid.ItemsSource = principals.Items;
        PrincipalsGrid.SelectedItem = selected is null ? null : principals.Items.FirstOrDefault(item =>
            item.Name == selected.Name && item.Host == selected.Host && item.Identity == selected.Identity);
        PrincipalNote.Text = principals.Note ?? "";
        StatusText.Text = $"{principals.Items.Count:N0} visible {(IsMySql ? "accounts" : "principals")}";
        await ReadSelectedAsync(database, Selected, token);
    }

    private async void SelectPrincipal(object sender, SelectionChangedEventArgs e)
    {
        if (_operation is null && _started && !_closed)
        {
            if (Selected is { } principal)
            {
                await RunAsync("Reading permissions…", canCancel: true, async token =>
                {
                    await ReadSelectedAsync(Database, principal, token);
                    StatusText.Text = $"{_principals?.Items.Count ?? 0:N0} visible {(IsMySql ? "accounts" : "principals")}";
                });
            }
            else
            {
                ResetDetails(null);
                UpdateButtons();
            }
        }
    }

    private async Task ReadSelectedAsync(string? database, SecurityPrincipal? principal, CancellationToken token)
    {
        ResetDetails(principal);
        if (principal is null)
        {
            return;
        }
        var details = await _server.ReadSecurityDetailsAsync(database, principal, token);
        if (!_closed)
        {
            GrantsGrid.ItemsSource = details.Grants;
            MembershipsGrid.ItemsSource = details.Memberships;
            DetailNote.Text = details.Note ?? "";
        }
    }

    private void ClearPrincipalList()
    {
        _principals = null;
        PrincipalsGrid.ItemsSource = null;
        PrincipalNote.Text = "";
        ResetDetails(null);
    }

    private void ResetDetails(SecurityPrincipal? principal)
    {
        SelectionName.Text = principal?.DisplayName ?? "Select an account or role";
        SelectionDetails.Text = principal?.Details ?? "";
        GrantsGrid.ItemsSource = null;
        MembershipsGrid.ItemsSource = null;
        DetailNote.Text = "";
    }

    private async void CreatePrincipal(object sender, RoutedEventArgs e)
    {
        if (_closed || _operation is not null)
        {
            return;
        }
        IReadOnlyList<SecurityPrincipal> logins = [];
        if (!IsMySql && Database is not null)
        {
            await RunAsync("Reading visible logins…", canCancel: true, async token =>
            {
                var serverPrincipals = await _server.ListSecurityPrincipalsAsync(null, token);
                logins = serverPrincipals.Items.Where(item => item.Kind is SecurityPrincipalKind.SqlLogin or SecurityPrincipalKind.WindowsLogin)
                    .ToArray();
                StatusText.Text = "";
            });
        }
        await EditAsync(SecurityEditorMode.New, null, logins: logins);
    }

    private async void EditRoles(object sender, RoutedEventArgs e) => await EditAsync(SecurityEditorMode.Roles, Selected);

    private async void EditPermissions(object sender, RoutedEventArgs e) => await EditAsync(SecurityEditorMode.Permissions, Selected);

    private async void SetPassword(object sender, RoutedEventArgs e) =>
        await EditAsync(SecurityEditorMode.Single, Selected, SecurityAction.SetPassword);

    private async void ToggleLock(object sender, RoutedEventArgs e) =>
        await EditAsync(SecurityEditorMode.Single, Selected, Selected?.Locked == true ? SecurityAction.Enable : SecurityAction.Disable);

    private async void DropPrincipal(object sender, RoutedEventArgs e) =>
        await EditAsync(SecurityEditorMode.Single, Selected, SecurityAction.DropPrincipal);

    private async Task EditAsync(SecurityEditorMode mode, SecurityPrincipal? principal, SecurityAction action = default,
        IReadOnlyList<SecurityPrincipal>? logins = null)
    {
        if (_closed || _operation is not null || (mode != SecurityEditorMode.New && principal is null))
        {
            return;
        }
        string? database = Database;
        var dialog = new SecurityChangeDialog(_server, database, mode, principal, action, _principals?.Items ?? [], logins ?? [])
        {
            Owner = Window.GetWindow(this)
        };
        if (dialog.ShowDialog() != true || dialog.Statement is not { } statement || _closed)
        {
            return;
        }

        string? password = dialog.TakePassword();
        await RunAsync("Applying security change…", canCancel: false, async token =>
        {
            try
            {
                await _server.ExecuteSecurityStatementAsync(database, statement, password, token);
            }
            finally
            {
                password = null;
            }
            try
            {
                await RefreshSnapshotAsync(database, principal, token);
                StatusText.Text = "Change applied.";
            }
            catch (Exception exception)
            {
                if (!_closed)
                {
                    ClearPrincipalList();
                    StatusText.Text = $"Change applied. Refresh to reload users and permissions. {exception.Message}";
                }
            }
        });
    }

    private async Task RunAsync(string activity, bool canCancel, Func<CancellationToken, Task> work)
    {
        if (_operation is not null || _closed)
        {
            return;
        }
        var operation = new RunningOperation(canCancel);
        _operation = operation;
        StatusText.Text = activity;
        UpdateButtons();
        try
        {
            await work(operation.Token);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!_closed)
            {
                StatusText.Text = canCancel ? exception.Message : $"{exception.Message} Refresh before retrying.";
            }
        }
        finally
        {
            try
            {
                await operation.FinishCancellationAsync();
            }
            catch (AggregateException)
            {
                // The operation has already stopped and the tab can close.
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

    private void UpdateButtons()
    {
        bool ready = !_closed && _operation is null;
        ScopePicker.IsEnabled = RefreshButton.IsEnabled = NewButton.IsEnabled = PrincipalsGrid.IsEnabled = ready;
        var principal = Selected;
        bool manage = ready && principal is not null && (!IsMySql || principal.Host is not null);
        bool mutable = manage && principal is { Protected: false, Kind: not SecurityPrincipalKind.Other };
        RolesButton.IsEnabled = PermissionsButton.IsEnabled = manage;
        DropButton.IsEnabled = mutable;
        LockButton.IsEnabled = mutable && principal is { Locked: not null } && principal.Type != "WINDOWS GROUP";
        LockButton.Content = (IsMySql, principal?.Locked) switch
        {
            (true, true) => "_Unlock…",
            (true, _) => "_Lock…",
            (false, true) => "_Enable…",
            _ => "Disa_ble…"
        };
        PasswordButton.IsEnabled = mutable && (principal?.Kind == SecurityPrincipalKind.SqlLogin ||
            IsMySql && principal?.Type != "Assigned role" &&
            principal?.Details is "caching_sha2_password" or "mysql_native_password" or "sha256_password");
    }

    private sealed record ScopeChoice(string Label, string? Database);
}
