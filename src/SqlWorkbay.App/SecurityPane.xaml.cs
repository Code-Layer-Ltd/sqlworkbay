using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class SecurityPane : UserControl
{
    private readonly WorkbayServer Server;
    private SecurityPrincipals? Principals;
    private RunningOperation? Operation;
    private bool Started;
    private bool Closed;
    private bool SettingScope;

    internal SecurityPane(WorkbayServer TargetServer, string? Database)
    {
        Server = TargetServer;
        InitializeComponent();
        SetScopes(Database);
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

    private bool IsMySql => Server.Engine == DatabaseEngine.MySql;
    internal string? Database => (ScopePicker.SelectedItem as ScopeChoice)?.Database;
    private SecurityPrincipal? Selected => PrincipalsGrid.SelectedItem as SecurityPrincipal;

    private async void LoadSecurityAsync(object Sender, RoutedEventArgs E)
    {
        if (!Started)
        {
            Started = true;
            await RefreshAsync();
        }
    }

    private void SetScopes(string? Database)
    {
        ScopeChoice[] Choices = [new("Server", null), .. Server.DatabaseNodes.Keys
            .Select(Name => new ScopeChoice($"Database · {Name}", Name))];
        SettingScope = true;
        ScopePicker.ItemsSource = Choices;
        ScopePicker.SelectedItem = Choices.FirstOrDefault(Choice => Choice.Database == Database) ?? Choices[0];
        SettingScope = false;
    }

    internal async Task SelectDatabaseAsync(string TargetDatabase)
    {
        if (IsMySql || Closed || Operation is not null || Database == TargetDatabase)
        {
            return;
        }
        SetScopes(TargetDatabase);
        if (Started)
        {
            ClearPrincipalList();
            await RefreshAsync();
        }
    }

    private async void ChangeScopeAsync(object Sender, SelectionChangedEventArgs E)
    {
        if (Started && !SettingScope && !Closed && Operation is null)
        {
            ClearPrincipalList();
            await RefreshAsync();
        }
    }

    private async void RefreshSecurityAsync(object Sender, RoutedEventArgs E)
    {
        if (Operation is null && !Closed)
        {
            string? TargetDatabase = Database;
            SetScopes(TargetDatabase);
            if (Database != TargetDatabase)
            {
                ClearPrincipalList();
            }
            await RefreshAsync();
        }
    }

    private Task RefreshAsync() => RunAsync("Reading users and roles…", CanCancel: true,
        Token => RefreshSnapshotAsync(Database, Selected, Token));

    private async Task RefreshSnapshotAsync(string? Database, SecurityPrincipal? SelectedArgument, CancellationToken Token)
    {
        var PrincipalsValue = await Server.ListSecurityPrincipalsAsync(Database, Token);
        Token.ThrowIfCancellationRequested();
        if (Closed)
        {
            return;
        }
        Principals = PrincipalsValue;
        PrincipalsGrid.ItemsSource = PrincipalsValue.Items;
        PrincipalsGrid.SelectedItem = SelectedArgument is null ? null : PrincipalsValue.Items.FirstOrDefault(Item =>
            Item.Name == SelectedArgument.Name && Item.Host == SelectedArgument.Host && Item.Identity == SelectedArgument.Identity);
        PrincipalNote.Text = PrincipalsValue.Note ?? "";
        StatusText.Text = $"{PrincipalsValue.Items.Count:N0} visible {(IsMySql ? "accounts" : "principals")}";
        await ReadSelectedAsync(Database, Selected, Token);
    }

    private async void SelectPrincipalAsync(object Sender, SelectionChangedEventArgs E)
    {
        if (Operation is null && Started && !Closed)
        {
            if (Selected is { } Principal)
            {
                await RunAsync("Reading permissions…", CanCancel: true, async Token =>
                {
                    await ReadSelectedAsync(Database, Principal, Token);
                    StatusText.Text = $"{Principals?.Items.Count ?? 0:N0} visible {(IsMySql ? "accounts" : "principals")}";
                });
            }
            else
            {
                ResetDetails(null);
                UpdateButtons();
            }
        }
    }

    private async Task ReadSelectedAsync(string? Database, SecurityPrincipal? Principal, CancellationToken Token)
    {
        ResetDetails(Principal);
        if (Principal is null)
        {
            return;
        }
        var Details = await Server.ReadSecurityDetailsAsync(Database, Principal, Token);
        if (!Closed)
        {
            GrantsGrid.ItemsSource = Details.Grants;
            MembershipsGrid.ItemsSource = Details.Memberships;
            DetailNote.Text = Details.Note ?? "";
        }
    }

    private void ClearPrincipalList()
    {
        Principals = null;
        PrincipalsGrid.ItemsSource = null;
        PrincipalNote.Text = "";
        ResetDetails(null);
    }

    private void ResetDetails(SecurityPrincipal? Principal)
    {
        SelectionName.Text = Principal?.DisplayName ?? "Select an account or role";
        SelectionDetails.Text = Principal?.Details ?? "";
        GrantsGrid.ItemsSource = null;
        MembershipsGrid.ItemsSource = null;
        DetailNote.Text = "";
    }

    private async void CreatePrincipalAsync(object Sender, RoutedEventArgs E)
    {
        if (Closed || Operation is not null)
        {
            return;
        }
        IReadOnlyList<SecurityPrincipal> Logins = [];
        if (!IsMySql && Database is not null)
        {
            await RunAsync("Reading visible logins…", CanCancel: true, async Token =>
            {
                var ServerPrincipals = await Server.ListSecurityPrincipalsAsync(null, Token);
                Logins = ServerPrincipals.Items.Where(Item => Item.Kind is SecurityPrincipalKind.SqlLogin or SecurityPrincipalKind.WindowsLogin)
                    .ToArray();
                StatusText.Text = "";
            });
        }
        await EditAsync(SecurityEditorMode.New, null, Logins: Logins);
    }

    private async void EditRolesAsync(object Sender, RoutedEventArgs E) => await EditAsync(SecurityEditorMode.Roles, Selected);

    private async void EditPermissionsAsync(object Sender, RoutedEventArgs E) => await EditAsync(SecurityEditorMode.Permissions, Selected);

    private async void SetPasswordAsync(object Sender, RoutedEventArgs E) =>
        await EditAsync(SecurityEditorMode.Single, Selected, SecurityAction.SetPassword);

    private async void ToggleLockAsync(object Sender, RoutedEventArgs E) =>
        await EditAsync(SecurityEditorMode.Single, Selected, Selected?.Locked == true ? SecurityAction.Enable : SecurityAction.Disable);

    private async void DropPrincipalAsync(object Sender, RoutedEventArgs E) =>
        await EditAsync(SecurityEditorMode.Single, Selected, SecurityAction.DropPrincipal);

    private async Task EditAsync(SecurityEditorMode Mode, SecurityPrincipal? Principal, SecurityAction Action = default,
        IReadOnlyList<SecurityPrincipal>? Logins = null)
    {
        if (Closed || Operation is not null || (Mode != SecurityEditorMode.New && Principal is null))
        {
            return;
        }
        string? TargetDatabase = Database;
        var Dialog = new SecurityChangeDialog(Server, TargetDatabase, Mode, Principal, Action, Principals?.Items ?? [], Logins ?? [])
        {
            Owner = Window.GetWindow(this)
        };
        if (Dialog.ShowDialog() != true || Dialog.Statement is not { } Statement || Closed)
        {
            return;
        }

        string? Password = Dialog.TakePassword();
        await RunAsync("Applying security change…", CanCancel: false, async Token =>
        {
            try
            {
                await Server.ExecuteSecurityStatementAsync(TargetDatabase, Statement, Password, Token);
            }
            finally
            {
                Password = null;
            }
            try
            {
                await RefreshSnapshotAsync(TargetDatabase, Principal, Token);
                StatusText.Text = "Change applied.";
            }
            catch (Exception Error)
            {
                if (!Closed)
                {
                    ClearPrincipalList();
                    StatusText.Text = $"Change applied. Refresh to reload users and permissions. {Error.Message}";
                }
            }
        });
    }

    private async Task RunAsync(string Activity, bool CanCancel, Func<CancellationToken, Task> Work)
    {
        if (Operation is not null || Closed)
        {
            return;
        }
        var CurrentOperation = new RunningOperation(CanCancel);
        Operation = CurrentOperation;
        StatusText.Text = Activity;
        UpdateButtons();
        try
        {
            await Work(CurrentOperation.Token);
        }
        catch (OperationCanceledException) when (CurrentOperation.Token.IsCancellationRequested)
        {
        }
        catch (Exception Error)
        {
            if (!Closed)
            {
                StatusText.Text = CanCancel ? Error.Message : $"{Error.Message} Refresh before retrying.";
            }
        }
        finally
        {
            try
            {
                await CurrentOperation.FinishCancellationAsync();
            }
            catch (AggregateException)
            {
                // The operation has already stopped and the tab can close.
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

    private void UpdateButtons()
    {
        bool Ready = !Closed && Operation is null;
        ScopePicker.IsEnabled = RefreshButton.IsEnabled = NewButton.IsEnabled = PrincipalsGrid.IsEnabled = Ready;
        var Principal = Selected;
        bool Manage = Ready && Principal is not null && (!IsMySql || Principal.Host is not null);
        bool Mutable = Manage && Principal is { Protected: false, Kind: not SecurityPrincipalKind.Other };
        RolesButton.IsEnabled = PermissionsButton.IsEnabled = Manage;
        DropButton.IsEnabled = Mutable;
        LockButton.IsEnabled = Mutable && Principal is { Locked: not null } && Principal.Type != "WINDOWS GROUP";
        LockButton.Content = (IsMySql, Principal?.Locked) switch
        {
            (true, true) => "_Unlock…",
            (true, _) => "_Lock…",
            (false, true) => "_Enable…",
            _ => "Disa_ble…"
        };
        PasswordButton.IsEnabled = Mutable && (Principal?.Kind == SecurityPrincipalKind.SqlLogin ||
            (IsMySql && Principal?.Type != "Assigned role" &&
            Principal?.Details is "caching_sha2_password" or "mysql_native_password" or "sha256_password"));
    }

    private sealed record ScopeChoice(string Label, string? Database);
}
