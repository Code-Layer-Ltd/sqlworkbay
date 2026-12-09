using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow : Window
{
    public static RoutedUICommand ConnectCommand { get; } = new("Connect", nameof(ConnectCommand), typeof(MainWindow));
    public static RoutedUICommand DisconnectCommand { get; } = new("Disconnect", nameof(DisconnectCommand), typeof(MainWindow));
    public static RoutedUICommand NewQueryCommand { get; } = new("New Query", nameof(NewQueryCommand), typeof(MainWindow));
    public static RoutedUICommand CloseQueryCommand { get; } = new("Close Tab", nameof(CloseQueryCommand), typeof(MainWindow));
    public static RoutedUICommand ToggleResultsCommand { get; } = new("Toggle Results Pane", nameof(ToggleResultsCommand), typeof(MainWindow));
    public static RoutedUICommand ExecuteQueryCommand { get; } = new("Execute query", nameof(ExecuteQueryCommand), typeof(MainWindow));
    public static RoutedUICommand RunPreviewCommand { get; } = new("Run Preview", nameof(RunPreviewCommand), typeof(MainWindow));
    public static RoutedUICommand ExplainQueryCommand { get; } = new("Explain query", nameof(ExplainQueryCommand), typeof(MainWindow));
    public static RoutedUICommand CancelOperationCommand { get; } = new("Cancel operation", nameof(CancelOperationCommand), typeof(MainWindow));

    private readonly ConnectionPreferencesFile PreferencesFile;
    private readonly LocalJsonFile<WorkbaySettings> SettingsFile;
    private readonly QueryHistory History;
    private readonly Func<bool> RequestUnsafeSqlConfirmation;
    private readonly Func<bool> RequestDiscardResultEditsConfirmation;
    private readonly DispatcherTimer ExecutionClock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly ObservableCollection<TabItem> WorkspaceTabs = [];
    private WorkbaySettings Settings = new();
    private WorkbaySettings? PendingSettings;
    private Task SettingsWrites = Task.CompletedTask;
    private string? SettingsSaveError;
    private readonly List<WorkbayServer> Servers = [];
    private readonly LocalJsonFile<ConnectionPreferences[]> ProfilesFile;
    private readonly ProfileEnvironmentsFile EnvironmentsFile;
    private ConnectionPreferences[] Profiles = [];
    private ProfileEnvironment[] ProfileEnvironments = ProfileEnvironment.Defaults;
    private WorkbayServer? SelectedServer;
    private ExplorerNode? ActiveDatabaseNode;
    private ConnectionPreferences? LastConnection;
    private TabItem? SettingsTab;
    private TabItem? HistoryTab;
    private RunningOperation? WorkspaceOperation;
    private string WorkspaceActivity = "Ready";
    private int QueryNumber;
    private bool UpdatingDatabaseSelector;
    private bool ConnectionPromptOpen;
    private bool IsClosing;
    private bool AllowClose;

    public MainWindow() : this(UserDataDirectory.Open())
    {
    }

    internal MainWindow(UserDataDirectory Data) : this(Path.Combine(Data.DirectoryPath, UserDataDirectory.ConnectionFile),
        OpenConnectionOnLoad: true, DraftDirectory: Path.Combine(Data.DirectoryPath, UserDataDirectory.QueryDraftsFolder))
    {
        if (Data.MigrationError is { } Error)
        {
            ReportStartupIssue("User data import incomplete", Error);
        }
    }

    internal MainWindow(string ConnectionPath, Func<bool>? ConfirmUnsafeSqlArgument = null, bool OpenConnectionOnLoad = false,
        Func<bool>? ConfirmDiscardResultEditsArgument = null, Func<string, MessageBoxResult>? ConfirmCloseQueryDocumentArgument = null,
        string? DraftDirectory = null, Func<bool, bool>? ConfirmEndTransactionArgument = null,
        Func<int, bool>? ConfirmReleaseTransactionsArgument = null)
    {
        PreferencesFile = new ConnectionPreferencesFile(ConnectionPath);
        string SettingsDirectory = Path.GetDirectoryName(Path.GetFullPath(ConnectionPath))!;
        ProfilesFile = new LocalJsonFile<ConnectionPreferences[]>(Path.Combine(SettingsDirectory, UserDataDirectory.ProfilesFile),
            ConnectionPreferencesFile.JsonOptions);
        EnvironmentsFile = new ProfileEnvironmentsFile(Path.Combine(SettingsDirectory, UserDataDirectory.EnvironmentsFile));
        SettingsFile = new LocalJsonFile<WorkbaySettings>(Path.Combine(SettingsDirectory, UserDataDirectory.SettingsFile));
        History = new QueryHistory(Path.Combine(SettingsDirectory, UserDataDirectory.HistoryFile));
        RequestUnsafeSqlConfirmation = ConfirmUnsafeSqlArgument ?? ConfirmUnsafeSql;
        RequestDiscardResultEditsConfirmation = ConfirmDiscardResultEditsArgument ?? ConfirmDiscardResultEdits;
        RequestCloseDocumentConfirmation = ConfirmCloseQueryDocumentArgument ?? ConfirmCloseQueryDocument;
        RequestEndTransactionConfirmation = ConfirmEndTransactionArgument ?? ConfirmEndTransaction;
        RequestReleaseTransactionConfirmation = ConfirmReleaseTransactionsArgument ?? ConfirmReleaseTransaction;
        DraftStore = new QueryDraftStore(DraftDirectory ?? Path.Combine(SettingsDirectory, "query-drafts"));
        string? QuerySettingsError = null;
        try
        {
            var SettingsValue = SettingsFile.Load();
            if (SettingsValue is not null && (SettingsValue.DefaultSelectLimit <= 0 || !Enum.IsDefined(SettingsValue.Theme)))
            {
                throw new JsonException("Check the theme and default SELECT row limit in settings.json.");
            }

            Settings = SettingsValue ?? Settings;
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
        {
            QuerySettingsError = Error.Message;
        }

        WorkbayThemes.Apply(Settings.Theme);
        InitializeComponent();
        InitializeToolbar();
        ApplyToolbarLayout();
        ApplyWordWrap();
        WrapWorkspaceTabs = Settings.WrapWorkspaceTabs;
        ExecutionClock.Tick += (_, _) => UpdateExecutionElapsed();
        ObjectTree.AddHandler(TreeViewItem.ExpandedEvent, new RoutedEventHandler(ExpandExplorerNodeAsync));
        string? ConnectionSettingsError = null;
        try
        {
            LastConnection = PreferencesFile.Load();
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
        {
            ConnectionSettingsError = $"Could not load the last connection. {Error.Message}";
        }
        try
        {
            Profiles = ReadSavedProfiles();
            if (LastConnection is { } Last)
            {
                LastConnection = RefreshProfileDetails(Last);
            }
        }
        catch (Exception ExceptionValue) when (ExceptionValue is IOException or UnauthorizedAccessException or JsonException)
        {
            ConnectionSettingsError ??= $"Could not load connection profiles. {ExceptionValue.Message}";
        }
        try
        {
            ProfileEnvironments = EnvironmentsFile.Load();
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
        {
            ConnectionSettingsError ??= $"Could not load profile environments. {Error.Message}";
        }
        RestoreQueryDocuments();
        if (ConnectionSettingsError is not null)
        {
            ReportStartupIssue("Connection settings unavailable", ConnectionSettingsError);
        }

        if (QuerySettingsError is not null)
        {
            ReportStartupIssue("Query settings unavailable", $"Using default settings. {QuerySettingsError}");
        }

        UpdateWorkspace();
        if (OpenConnectionOnLoad)
        {
            Loaded += OpenStartupConnectionAsync;
        }
    }

    private QueryPane? ActiveQuery => (QueryTabs?.SelectedItem as TabItem)?.Content as QueryPane;
    private WorkbayServer? CurrentServer => ActiveQuery is { } Query ? Query.Server :
        (QueryTabs?.SelectedItem as WorkspaceTabItem)?.Server ?? SelectedServer;
    private IEnumerable<QueryPane> Queries => WorkspaceTabs.Select(Tab => Tab.Content).OfType<QueryPane>();
    private bool WorkspaceIdle => WorkspaceOperation is null && !IsClosing;
    private RunningOperation? ActiveOperation => ActiveQuery?.Operation ?? WorkspaceOperation;

    private bool CanEditDatabase =>
        WorkspaceIdle && ActiveQuery is { Operation: null, Server: not null };

    private bool CanExecuteInActiveTab =>
        WorkspaceIdle && ActiveQuery is { Operation: null, SessionLost: false, Server: not null };

    private bool CanConnectNow =>
        WorkspaceIdle && !ConnectionPromptOpen && ActiveQuery?.Operation is null;

    private bool CanDisconnectNow =>
        WorkspaceIdle && CurrentServer is { } Server && Queries.All(Query => Query.Server != Server || Query.Operation is null);

    private void CanConnect(object Sender, CanExecuteRoutedEventArgs E) => E.CanExecute = CanConnectNow;

    private async void ConnectToServerAsync(object Sender, ExecutedRoutedEventArgs E) =>
        await ConnectAsync(ActiveQuery);

    private async Task ConnectAsync(QueryPane? Active, bool ChangeActiveServer = false,
        (ConnectionPreferences Preferences, string Message)? StartupFailure = null)
    {
        if (!CanConnectNow)
        {
            return;
        }

        if (!ChangeActiveServer && Active is { SessionLost: true, Server: { } ReconnectServer })
        {
            await ReconnectQueryAsync(Active, ReconnectServer);
            return;
        }

        var Previous = StartupFailure?.Preferences ?? GetPreviousConnection(Active);
        if (Previous is not null && Active is { Server: null, Target: not null, Database: { } DraftDatabase } &&
            (Previous.Database.Length == 0 || DatabaseProviders.Get(Previous.Engine).ReconnectToChangeDatabase))
        {
            Previous = Previous with { Database = DraftDatabase };
        }
        string? ReconnectTarget = !ChangeActiveServer && Active is { Server: null } ? Active.Target : null;
        var Dialog = new ConnectionDialog(Previous, Profiles, Active?.Engine, ReconnectTarget, StartupFailure?.Message) { Owner = this };
        bool? Accepted;
        ConnectionPromptOpen = true;
        try
        {
            Accepted = Dialog.ShowDialog();
        }
        finally
        {
            ConnectionPromptOpen = false;
            UpdateActiveServer();
        }
        if (Accepted != true || Dialog.Connection is not { } Connection)
        {
            return;
        }

        var (Request, Catalog, Session) = Connection;
        bool SessionAttached = false;
        try
        {
            await RunOperationAsync(null, "Loading connection…", FinishConnectionAsync);
        }
        finally
        {
            if (!SessionAttached)
            {
                await Session.DisposeAsync();
                Catalog.DisposeConnection();
            }
        }

        async Task FinishConnectionAsync(CancellationToken Token)
        {
            var (Databases, ExplorerError) = await LoadConnectionDatabasesAsync(Catalog, Token);

            Token.ThrowIfCancellationRequested();
            string? SettingsError = await SaveConnectionAsync(Request, Token);
            Token.ThrowIfCancellationRequested();
            Catalog.ApplyProfileDetails(LastConnection ?? Request.Preferences);
            bool Matches = Active is { Server: null } && MatchesTarget(Active, Catalog);
            Catalog.Version = Session.ServerVersion;
            string? TargetDatabase = NormalizeDatabase(Session.CurrentDatabase);
            Catalog.Database = TargetDatabase;
            var Query = Active is not null && (ChangeActiveServer ||
                (Active.Server is null && (Matches || Active.Target is null || Active.RequireConnectionSelection)))
                ? Active : AddQuery("", TargetDatabase, Server: Catalog);
            await SetQueryServerAsync(Query, Catalog, Session);
            SessionAttached = true;
            Servers.Add(Catalog);
            SelectedServer = Catalog;
            if (!ChangeActiveServer)
            {
                foreach (var Pane in Queries.Where(Pane => Pane.Server is null && MatchesTarget(Pane, Catalog)).ToArray())
                {
                    Pane.Database ??= TargetDatabase;
                    Pane.AttachServer(Catalog);
                    Pane.Activity = "Ready";
                    Pane.ClearOutput();
                }
            }

            Query.Activity = "Ready";
            ShowDatabases(Catalog, Databases ?? [], Databases is null ? "Use Refresh to load databases." : null);

            string Message = $"Connected to {Catalog.NameWithVersion(Catalog.Version)}.";
            if (SettingsError is not null)
            {
                Message += Environment.NewLine + SettingsError;
            }

            if (ExplorerError is not null)
            {
                Message += Environment.NewLine + ExplorerError;
            }

            WorkspaceActivity = ExplorerError is not null ? "Connected · Object Explorer unavailable" :
                SettingsError is not null ? "Connected · settings unavailable" : "Connected";
            Query.ShowMessage(Message, SelectMessages: SettingsError is not null || ExplorerError is not null);
        }
    }

    private ConnectionPreferences? GetPreviousConnection(QueryPane? Active)
    {
        var Previous = Active is { ProfileId: { } ProfileId }
            ? Profiles.FirstOrDefault(Profile => Profile.ProfileId == ProfileId &&
                Profile.Engine == Active.Engine && Profile.Endpoint == Active.Target) : null;
        Previous = Active?.DisconnectedConnection ?? Previous;
        if (Previous is null && LastConnection is { } Last &&
            (Active?.Target is null || (Active.Engine == Last.Engine && Active.Target == Last.Endpoint)) &&
            (Active?.DocumentFile is null ||
                Active.Provider.FileType == DatabaseProviders.Get(Last.Engine).FileType))
        {
            Previous = Last;
        }
        return Previous;
    }

    private static async Task<(IReadOnlyList<string>? Databases, string? Error)> LoadConnectionDatabasesAsync(
        WorkbayServer Server, CancellationToken Token)
    {
        try
        {
            return (await Server.ListDatabasesAsync(Token), null);
        }
        catch (Exception Error) when (!Token.IsCancellationRequested)
        {
            return (null, $"Object Explorer could not load databases. {Error.Message}");
        }
    }

    private Task ReconnectQueryAsync(QueryPane Query, WorkbayServer Server) =>
        RunOperationAsync(Query, "Reconnecting query tab…", async Token =>
        {
            await OpenSessionAsync(Query, Server, Query.Database, Token);
            Report(Query, "Query tab reconnected", $"Opened a new {Server.Name} session for this tab.");
        });

    private static bool MatchesTarget(QueryPane Pane, WorkbayServer Server) => !Pane.RequireConnectionSelection && Pane.Engine == Server.Engine &&
        (Pane.ProfileId is null || Pane.ProfileId == Server.Preferences.ProfileId) &&
        (Pane.Target is null || Pane.Target == Server.Preferences.Endpoint) &&
        (Pane.ConnectionIdentity is null || Pane.ConnectionIdentity == Server.Preferences.QueryTargetFingerprint);

    private async Task<string?> SaveConnectionAsync(ConnectionRequest Request, CancellationToken Token)
    {
        var Preferences = Request.Preferences;
        LastConnection = Preferences;
        try
        {
            using var Lease = Preferences.ProfileId is not null ? await ProfilesFile.AcquireWriteLeaseAsync(Token) : null;
            if (Preferences.ProfileId is { } Id)
            {
                var Current = ProfilesFile.Load() ?? [];
                var Previous = Current.FirstOrDefault(Profile => Profile?.ProfileId == Id);
                if (Previous is null && Profiles.Any(Profile => Profile.ProfileId == Id))
                {
                    // This window opened the profile before another window removed it.
                    LastConnection = Preferences = Preferences.WithoutProfileDetails();
                    Profiles = SavedProfiles(Current);
                }
                else
                {
                    if (Previous is not null)
                    {
                        LastConnection = Preferences = Preferences.WithProfileDetails(Previous);
                    }
                    if (Preferences.RememberPassword)
                    {
                        WindowsCredentials.SaveScoped(Preferences, Request.Secret);
                    }
                    var ProfilesValue = Current.Where(Profile => Profile is not null && Profile.ProfileId != Id).Append(Preferences)
                        .OrderBy(Profile => Profile.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
                    await ProfilesFile.SaveAsync(ProfilesValue, Token);
                    Profiles = SavedProfiles(ProfilesValue);
                    if (Previous is not null && (!Preferences.RememberPassword || !WindowsCredentials.SameTarget(Previous, Preferences)))
                    {
                        WindowsCredentials.RemoveScoped(Previous);
                    }
                    if (WindowsCredentials.Read(Id) is not null)
                    {
                        WindowsCredentials.Save(Id, Preferences.User, null);
                    }
                }
            }
            await PreferencesFile.SaveAsync(Preferences, Token);
            return null;
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or Win32Exception or JsonException)
        {
            return $"Could not save connection preferences. {Error.Message}";
        }
    }

    private void CanDisconnect(object Sender, CanExecuteRoutedEventArgs E) => E.CanExecute = CanDisconnectNow;

    private async void DisconnectFromServerAsync(object Sender, ExecutedRoutedEventArgs E)
    {
        if (CanDisconnectNow && CurrentServer is { } Server)
        {
            await DisconnectFromExplorerAsync(Server);
        }
    }

    private async void DisconnectExplorerServerAsync(object Sender, RoutedEventArgs E)
    {
        if (GetContextNode(Sender)?.Server is { } Server)
        {
            await DisconnectFromExplorerAsync(Server);
        }
    }

    private async Task DisconnectFromExplorerAsync(WorkbayServer Server)
    {
        var Attached = Queries.Where(Query => Query.Server == Server).ToArray();
        if (!WorkspaceIdle || Attached.Any(Query => Query.Operation is not null) ||
            !ConfirmReleaseTransactions(Attached) || !ConfirmDiscardEdits(Attached))
        {
            return;
        }
        await RunOperationAsync(null, "Disconnecting…", async _ =>
        {
            await DisconnectServerAsync(Server);
            WorkspaceActivity = "Disconnected";
        }, CanCancel: false);
    }

    private void CanNewQuery(object Sender, CanExecuteRoutedEventArgs E) => E.CanExecute = WorkspaceIdle;

    private void NewQuery(object Sender, ExecutedRoutedEventArgs E)
    {
        if (WorkspaceIdle)
        {
            AddQuery("").Editor.Focus();
        }
    }

    private QueryPane AddQuery(string Sql, string? Database = null, SqlFileReference? File = null, WorkbayServer? Server = null) =>
        AddQuery(new QueryDraft(Guid.NewGuid(), ++QueryNumber, Sql, File, Engine: Server?.Engine ?? ActiveQuery?.Engine ?? DatabaseProviders.DefaultEngine),
            Database, Server: Server ?? CurrentServer);

    private QueryPane AddQuery(QueryDraft Draft, string? Database = null, bool Activate = true, WorkbayServer? Server = null)
    {
        var Query = new QueryPane(Draft, Database ?? Draft.Database ?? (ActiveQuery?.Server == Server ? ActiveQuery?.Database : null) ?? Server?.Database);
        if (Server is not null)
        {
            Query.AttachServer(Server);
        }
        Query.SetWordWrap(Settings.QueryWordWrap);
        Query.ExportRequested += ExportResultAsync;
        Query.OutputVisibilityChanged += UpdateResultsToggle;
        Query.PrepareEditAsync = PrepareResultEditAsync;
        Query.ApplyEditsAsync = ApplyResultEditsAsync;
        Query.PrepareRowActionAsync = PrepareResultRowActionAsync;
        Query.ApplyRowActionAsync = ApplyResultRowActionAsync;
        var Tab = AddWorkspaceTab(Query.DocumentName, Query, Activate);
        UpdateQueryDocumentCaption(Tab, Query);
        Query.DocumentChanged += () =>
        {
            UpdateQueryDocumentCaption(Tab, Query);
            QueueDraftCheckpoint();
        };
        QueueDraftCheckpoint();
        return Query;
    }

    private WorkspaceTabItem AddWorkspaceTab(string Title, FrameworkElement Pane, bool Activate = true, WorkbayServer? TargetServer = null)
    {
        var Item = new WorkspaceTabItem
        {
            Server = TargetServer,
            Header = Title,
            HeaderTemplate = (DataTemplate)Resources["QueryTabHeader"],
            Style = (Style)Resources["WorkspaceTabStyle"],
            IsPinned = Pane is QueryPane { IsPinned: true },
            Content = Pane,
        };
        if (Item.IsPinned)
        {
            WorkspaceTabs.Insert(PinnedTabCount, Item);
        }
        else
        {
            WorkspaceTabs.Add(Item);
        }
        if (Activate)
        {
            QueryTabs.SelectedItem = Item;
        }
        return Item;
    }

    private static T? FindAncestor<T>(DependencyObject? Element) where T : DependencyObject
    {
        while (Element is not null)
        {
            if (Element is T Candidate)
            {
                return Candidate;
            }
            Element = Element is Visual ? VisualTreeHelper.GetParent(Element) : (Element as FrameworkContentElement)?.Parent;
        }
        return null;
    }

    private void CanCloseQuery(object Sender, CanExecuteRoutedEventArgs E)
    {
        var Item = E.Parameter as TabItem ?? QueryTabs?.SelectedItem as TabItem;
        E.CanExecute = WorkspaceIdle && IsClosableTab(Item);
    }

    private async void CloseQueryAsync(object Sender, ExecutedRoutedEventArgs E)
    {
        if ((E.Parameter as TabItem ?? QueryTabs.SelectedItem as TabItem) is { } Item)
        {
            await CloseTabsAsync([Item]);
        }
    }

    private async void CloseTabFromMenuAsync(object Sender, RoutedEventArgs E)
    {
        if (ContextTab(Sender) is { } Tab)
        {
            await CloseTabsAsync([Tab]);
        }
    }

    private async void CloseTabsToRightFromMenuAsync(object Sender, RoutedEventArgs E)
    {
        if (ContextTab(Sender) is { } Tab)
        {
            await CloseTabsAsync(TabsToRight(Tab));
        }
    }

    private async void CloseAllTabsFromMenuAsync(object Sender, RoutedEventArgs E) =>
        await CloseTabsAsync(WorkspaceTabs.Where(Tab => !IsPinned(Tab)).ToArray());

    private static TabItem? ContextTab(object Sender) =>
        Sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement { Tag: TabItem Tab } } } ? Tab : null;

    private TabItem[] TabsToRight(TabItem Tab)
    {
        int Index = QueryTabs.Items.IndexOf(Tab);
        return Index < 0 ? [] : WorkspaceTabs.Skip(Index + 1).Where(Item => !IsPinned(Item)).ToArray();
    }

    private bool CanCloseTabs(TabItem[] Items) =>
        WorkspaceIdle && Items.Length > 0 && Items.All(Item => QueryTabs.Items.Contains(Item) && IsClosableTab(Item));

    private static bool IsClosableTab(TabItem? Item) =>
        Item?.Content is not QueryPane { Operation: not null };

    private async Task CloseTabsAsync(TabItem[] Items)
    {
        var Queries = Items.Select(Item => Item.Content).OfType<QueryPane>().ToArray();
        if (!CanCloseTabs(Items) || !ConfirmReleaseTransactions(Queries) || !ConfirmDiscardEdits(Queries))
        {
            return;
        }

        await RunOperationAsync(null, Items.Length == 1 ? "Closing tab…" : "Closing tabs…", async Token =>
        {
            foreach (var Query in Queries)
            {
                Query.SetEditorReadOnly(true);
            }
            try
            {
                WorkspaceActivity = "Ready";
                if (!await ConfirmCloseQueryDocumentsAsync(Queries, Token))
                {
                    return;
                }

                await Task.WhenAll(Items.Select(ReleaseTabAsync));
                foreach (var Item in Items)
                {
                    RemoveWorkspaceTab(Item);
                }
            }
            finally
            {
                foreach (var Query in Queries)
                {
                    Query.SetEditorReadOnly(false);
                }
            }
        }, CanCancel: false);
    }

    private static async Task ReleaseTabAsync(TabItem Item)
    {
        if (Item.Content is QueryPane Query)
        {
            await ReleaseSessionAsync(Query);
            Query.ReleaseResultStorage();
        }
        else if (Item.Content is ProcessListPane Processes)
        {
            await Processes.CloseAsync();
        }
        else if (Item.Content is QueryProfilerPane Profiler)
        {
            await Profiler.CloseAsync();
        }
        else if (Item.Content is SecurityPane Security)
        {
            await Security.CloseAsync();
        }
        else if (Item.Content is ServerDiagnosticsPane Diagnostics)
        {
            await Diagnostics.CloseAsync();
        }
        else if (Item.Content is ObjectPropertiesPane Properties)
        {
            await Properties.CloseAsync();
        }
    }

    private void RemoveWorkspaceTab(TabItem Item)
    {
        foreach (var Server in Servers)
        {
            if (ReferenceEquals(Server.ProcessTab, Item))
            {
                Server.ProcessTab = null;
            }
            if (ReferenceEquals(Server.ProfilerTab, Item))
            {
                Server.ProfilerTab = null;
            }
            if (Item.Content is TableDesignerPane Designer && Server.DesignerTabs.GetValueOrDefault(Designer.Table) == Item)
            {
                Server.DesignerTabs.Remove(Designer.Table);
            }
        }
        if (ReferenceEquals(SettingsTab, Item))
        {
            SettingsTab = null;
        }
        if (ReferenceEquals(HistoryTab, Item))
        {
            HistoryTab = null;
        }
        WorkspaceTabs.Remove(Item);
        if (Item.Content is QueryPane)
        {
            QueueDraftCheckpoint();
        }
    }

    private void CanToggleResults(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = !IsClosing && ActiveQuery is not null;

    private void ToggleResults(object Sender, ExecutedRoutedEventArgs E) => ActiveQuery?.ToggleOutput();

    private void ChangeResultsPaneVisibility(object Sender, RoutedEventArgs E)
    {
        if (!IsClosing && ActiveQuery is { } Query &&
            ToggleResultsButton.IsChecked is { } Visible && Query.IsOutputVisible != Visible)
        {
            Query.ToggleOutput();
        }
    }

    private void UpdateResultsToggle()
    {
        bool? OutputVisible = ActiveQuery?.IsOutputVisible;
        ToggleResultsButton.IsEnabled = !IsClosing && OutputVisible is not null;
        ToggleResultsButton.IsChecked = OutputVisible == true;
        ToggleResultsMenuItem.IsChecked = OutputVisible == true;
        ToggleResultsButton.ToolTip = OutputVisible switch
        {
            true => "Hide Results Pane (Ctrl+R)",
            false => "Show Results Pane (Ctrl+R)",
            null => "Toggle Results Pane (Ctrl+R)"
        };
    }

    private void OpenSettings(object Sender, RoutedEventArgs E) => ShowSettings();

    private SettingsPane? ShowSettings()
    {
        if (!WorkspaceIdle)
        {
            return null;
        }

        if (SettingsTab is { Content: SettingsPane Current } Existing)
        {
            QueryTabs.SelectedItem = Existing;
            return Current;
        }

        var Pane = new SettingsPane(Settings);
        Pane.SettingsChanged += ApplySettings;
        Pane.ShowSaveStatus(SettingsSaveError);
        SettingsTab = AddWorkspaceTab("Settings", Pane);
        Pane.Categories.Focus();
        return Pane;
    }

    private void ApplySettings(WorkbaySettings SettingsArgument)
    {
        var Previous = Settings;
        if (SettingsArgument == Previous)
        {
            return;
        }

        Settings = SettingsArgument;
        if (Previous.Theme != SettingsArgument.Theme)
        {
            WorkbayThemes.Apply(SettingsArgument.Theme);
        }
        if (Previous.QueryWordWrap != SettingsArgument.QueryWordWrap)
        {
            ApplyWordWrap();
        }
        if (Previous.WrapWorkspaceTabs != SettingsArgument.WrapWorkspaceTabs)
        {
            WrapWorkspaceTabs = SettingsArgument.WrapWorkspaceTabs;
            RevealSelectedWorkspaceTab();
        }
        if (Previous.ToolbarButtons != SettingsArgument.ToolbarButtons || Previous.ToolbarIconsOnly != SettingsArgument.ToolbarIconsOnly)
        {
            ApplyToolbarLayout();
        }
        if (SettingsTab?.Content is SettingsPane Pane)
        {
            Pane.RefreshToolbarAndEditorOptions(SettingsArgument);
        }
        PendingSettings = SettingsArgument;
        if (SettingsWrites.IsCompleted)
        {
            SettingsWrites = SavePendingSettingsAsync();
        }
    }

    private async Task SavePendingSettingsAsync()
    {
        while (PendingSettings is { } Settings)
        {
            PendingSettings = null;
            try
            {
                await SettingsFile.SaveAsync(Settings, CancellationToken.None);
                SettingsSaveError = null;
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException)
            {
                SettingsSaveError = $"Could not save settings. {Error.Message}";
            }
            (SettingsTab?.Content as SettingsPane)?.ShowSaveStatus(SettingsSaveError);
        }
    }

    private void OpenQueryHistory(object Sender, RoutedEventArgs E)
    {
        if (!WorkspaceIdle)
        {
            return;
        }

        if (HistoryTab is null)
        {
            var Pane = new QueryHistoryPane(History);
            Pane.OpenRequested += OpenHistoryEntry;
            HistoryTab = AddWorkspaceTab("Query History", Pane);
            Pane.SearchInput.Focus();
        }
        else
        {
            QueryTabs.SelectedItem = HistoryTab;
        }
    }

    private void OpenHistoryEntry(QueryHistoryEntry Entry)
    {
        if (WorkspaceIdle)
        {
            var Matches = Entry.ConnectionIdentity is null ? [] : Servers.Where(Server => Server.Engine == Entry.Engine &&
                Entry.Server == Server.Preferences.Endpoint && Entry.ProfileId == Server.Preferences.ProfileId &&
                Entry.ConnectionIdentity == Server.Preferences.QueryTargetFingerprint).Take(2).ToArray();
            var Server = Matches is [var Match] ? Match : null;
            var Query = AddQuery(new QueryDraft(Guid.NewGuid(), ++QueryNumber, Entry.Sql, Engine: Entry.Engine, ProfileId: Entry.ProfileId,
                Target: Entry.Server, Database: Entry.Database, RequireConnectionSelection: Server is null,
                ConnectionIdentity: Entry.ConnectionIdentity), Server: Server);
            if (Server is null)
            {
                SetActivity(Query, "Choose a connection for this history entry");
            }
            Query.Editor.Focus();
        }
    }

    private void RecordHistory(QueryPane Query, string Sql)
    {
        if (Settings.RecordQueryHistory && Query.Server is { } Server)
        {
            History.Record(Server.Preferences.Endpoint, Query.Session?.CurrentDatabase ?? Query.Database, Sql,
                Server.Engine, Server.Preferences.ProfileId, Server.ConnectionLabel, Server.Preferences.QueryTargetFingerprint);
        }
    }

    private void QueryTabChanged(object Sender, SelectionChangedEventArgs E)
    {
        if (ReferenceEquals(E.Source, QueryTabs))
        {
            if (E.AddedItems.OfType<TabItem>().Concat(E.RemovedItems.OfType<TabItem>()).Any(Tab => Tab.Content is QueryPane))
            {
                QueueDraftCheckpoint();
            }
            if (ActiveQuery?.Server is { } Server)
            {
                SelectedServer = Server;
            }
            UpdateWorkspace();
            RevealSelectedWorkspaceTab();
        }
    }

    private async void RefreshExplorerAsync(object Sender, RoutedEventArgs E)
    {
        if (((ObjectTree.SelectedItem as ExplorerNode)?.Server ?? CurrentServer ?? SelectedServer) is { } Catalog && WorkspaceIdle)
        {
            await RunOperationAsync(null, "Loading databases…", async Token =>
            {
                ShowDatabases(Catalog, await Catalog.ListDatabasesAsync(Token));
                WorkspaceActivity = "Object Explorer refreshed";
            });
        }
    }

    private void ShowDatabases(WorkbayServer Catalog, IReadOnlyList<string> Databases, string? EmptyText = null)
    {
        CancelExplorerLoads(Catalog);
        Catalog.ExplorerLifetime = new CancellationTokenSource();
        var TargetServer = new ExplorerNode($"{Catalog.Name} · {Catalog.TargetName}{Catalog.AccessModeLabel}", ExplorerNodeKind.Server)
        {
            IsExpanded = true,
            Server = Catalog
        };
        Catalog.Root = TargetServer;
        var Folder = new ExplorerNode("Databases", ExplorerNodeKind.DatabasesFolder) { IsExpanded = true, Server = Catalog };
        TargetServer.Children.Add(Folder);
        var ServerFeatures = new ExplorerNode("Server Features", ExplorerNodeKind.Folder) { Server = Catalog };
        AddFeature(DatabaseFeatures.ProcessList, "Process List", ExplorerNodeKind.ProcessList);
        AddFeature(DatabaseFeatures.Profiler, "Query Profiler", ExplorerNodeKind.QueryProfiler);
        AddFeature(DatabaseFeatures.Security, "Users and Permissions", ExplorerNodeKind.Security);
        AddFeature(DatabaseFeatures.Diagnostics, "Server Diagnostics", ExplorerNodeKind.ServerDiagnostics);
        if (ServerFeatures.Children.Count > 0)
        {
            TargetServer.Children.Add(ServerFeatures);
        }
        Catalog.DatabaseNodes.Clear();
        SetExplorerDatabases(Catalog, Folder, Databases, EmptyText);

        ShowExplorerServers();
        InvalidateCompletionMetadata(Catalog);

        UpdateActiveDatabase();

        void AddFeature(DatabaseFeatures Feature, string Name, ExplorerNodeKind Kind)
        {
            if (Catalog.Supports(Feature))
            {
                ServerFeatures.Children.Add(new ExplorerNode(Name, Kind) { Server = Catalog });
            }
        }
    }

    private async void ExpandExplorerNodeAsync(object Sender, RoutedEventArgs E)
    {
        if (E.OriginalSource is not TreeViewItem { DataContext: ExplorerNode { NeedsLoad: true, IsLoading: false } Node })
        {
            return;
        }

        if (Node.Kind is ExplorerNodeKind.Table or ExplorerNodeKind.View)
        {
            Node.SetTableFolders();
            return;
        }

        if (IsClosing || Node.Server is not { ExplorerLifetime: { } Lifetime } Catalog)
        {
            return;
        }

        await LoadExplorerNodeAsync(Catalog, Node, Lifetime.Token);
    }

    private static async Task LoadExplorerNodeAsync(WorkbayServer Catalog, ExplorerNode Node, CancellationToken Token, bool Refresh = false)
    {
        var Table = Node.Item;
        int Version = Node.BeginLoad(ShowPlaceholder: !Refresh);
        try
        {
            if (Node.Kind == ExplorerNodeKind.Database)
            {
                await LoadDatabaseObjectsAsync(Catalog, Node, Token, Version, Refresh);
            }
            else if (Node is
            { Kind: ExplorerNodeKind.Schema or ExplorerNodeKind.TablesFolder or ExplorerNodeKind.ViewsFolder, DatabaseName: { } CatalogDatabase })
            {
                var Objects = await (!Refresh && Catalog.Completion is { } Metadata
                    ? Metadata.ReadObjectsAsync(CatalogDatabase, Token) : Catalog.ListObjectsAsync(CatalogDatabase, Token));
                Token.ThrowIfCancellationRequested();
                if (Node.IsCurrentLoad(Version))
                {
                    Node.UpdateCatalogObjects(Objects);
                }
            }
            else if (Node is
            {
                Kind: ExplorerNodeKind.RoutineFolder,
                DatabaseName: { } Database,
                Schema: { } Schema,
                RoutineKind: { } Kind
            })
            {
                var Routines = await Catalog.Connection.ListRoutinesAsync(Database, Schema, Kind, Token);
                Token.ThrowIfCancellationRequested();
                if (Node.IsCurrentLoad(Version))
                {
                    Node.SetRoutines(Routines);
                }
            }
            else if (Table is not null && Node.TablePart is { } Part)
            {
                var Members = await Catalog.ListTableMembersAsync(Table, Part, Token);
                Token.ThrowIfCancellationRequested();
                if (Node.IsCurrentLoad(Version) && Node.Item == Table)
                {
                    Node.SetTableMembers(Members);
                }
            }
        }
        catch (Exception Error) when (!Refresh)
        {
            if (!Token.IsCancellationRequested && Node.IsCurrentLoad(Version) && Node.Item == Table)
            {
                Node.ShowLoadError(Error.Message);
            }
        }
        finally
        {
            Node.FinishLoad(Version);
        }
    }

    private static async Task LoadDatabaseObjectsAsync(WorkbayServer Catalog, ExplorerNode Node, CancellationToken Token,
        int? Version = null, bool Refresh = false)
    {
        var Contents = await ReadExplorerDatabaseAsync(Catalog, Node.Name, Token, Refresh);
        if (Version is null || Node.IsCurrentLoad(Version.Value))
        {
            Node.SetObjects(Contents.Objects, Contents.Schemas);
        }
    }

    private static async Task<ExplorerDatabaseContents> ReadExplorerDatabaseAsync(
        WorkbayServer Catalog, string Database, CancellationToken Token, bool Refresh = false)
    {
        var Metadata = Refresh ? null : Catalog.Completion;
        var ObjectTask = Metadata?.ReadObjectsAsync(Database, Token) ?? Catalog.ListObjectsAsync(Database, Token);
        bool HasSchemas = Catalog.Supports(DatabaseFeatures.Schemas);
        var SchemaTask = HasSchemas && !Catalog.Provider.UsesConnectionString
            ? Metadata?.ReadSchemasAsync(Database, Token) ?? Catalog.Connection.ListSchemasAsync(Database, Token) : null;
        if (SchemaTask is not null)
        {
            await Task.WhenAll(ObjectTask, SchemaTask);
        }
        var Objects = await ObjectTask;
        IReadOnlyList<string>? Schemas = null;
        if (HasSchemas)
        {
            Schemas = SchemaTask is null
                ? Objects.Select(Item => Item.Schema).Where(Schema => Schema.Length > 0).Distinct(StringComparer.Ordinal).ToArray()
                : await SchemaTask;
        }
        Token.ThrowIfCancellationRequested();
        return new ExplorerDatabaseContents(Objects, Schemas);
    }

    private sealed record ExplorerDatabaseContents(IReadOnlyList<DatabaseObject> Objects, IReadOnlyList<string>? Schemas);

    private static void CancelExplorerLoads(WorkbayServer Server)
    {
        var Lifetime = Server.ExplorerLifetime;
        Server.ExplorerLifetime = null;
        Lifetime?.Cancel();
        Lifetime?.Dispose();
    }

    private async void OnExplorerHeaderDoubleClickAsync(object Sender, MouseButtonEventArgs E)
    {
        if (E.ChangedButton != MouseButton.Left || Sender is not FrameworkElement { DataContext: ExplorerNode Node } Header)
        {
            return;
        }

        if (Node.Kind == ExplorerNodeKind.Database)
        {
            E.Handled = true;
            if (Node.IsActive)
            {
                if (FindAncestor<TreeViewItem>(Header) is { } Item)
                {
                    Item.SetCurrentValue(TreeViewItem.IsExpandedProperty, !Item.IsExpanded);
                }
            }
            else
            {
                await ActivateExplorerDatabaseAsync(Node);
            }
        }
        else if (Node.Kind == ExplorerNodeKind.ProcessList)
        {
            E.Handled = true;
            OpenProcessList(Node.Server);
        }
        else if (Node.Kind == ExplorerNodeKind.QueryProfiler)
        {
            E.Handled = true;
            OpenQueryProfiler(Node.Server);
        }
        else if (Node.Kind == ExplorerNodeKind.Routine)
        {
            E.Handled = true;
            await OpenRoutineDefinitionAsync(Node, ScriptChanges: false);
        }
        else if (Node.Kind == ExplorerNodeKind.Security)
        {
            E.Handled = true;
            OpenSecurity(Node.Server);
        }
        else if (Node.Kind == ExplorerNodeKind.ServerDiagnostics)
        {
            E.Handled = true;
            OpenServerDiagnostics(Node.Server);
        }
    }

    private void OpenProcessListFromMenu(object Sender, RoutedEventArgs E) => OpenProcessList(GetContextNode(Sender)?.Server);

    private void OpenProcessList(WorkbayServer? Server = null)
    {
        if (!WorkspaceIdle || (Server ?? CurrentServer ?? SelectedServer) is not { } Catalog || !Catalog.Supports(DatabaseFeatures.ProcessList))
        {
            return;
        }

        SelectedServer = Catalog;
        if (Catalog.ProcessTab is { } Existing)
        {
            QueryTabs.SelectedItem = Existing;
            return;
        }

        Catalog.ProcessTab = AddWorkspaceTab("Process List", new ProcessListPane(Catalog), TargetServer: Catalog);
        Catalog.ProcessTab.ToolTip = Catalog.Preferences.TargetName;
    }

    private void OpenQueryProfilerFromMenu(object Sender, RoutedEventArgs E) => OpenQueryProfiler(GetContextNode(Sender)?.Server);

    private void OpenQueryProfiler(WorkbayServer? Server = null)
    {
        if (!WorkspaceIdle || (Server ?? CurrentServer ?? SelectedServer) is not { } Catalog || !Catalog.Supports(DatabaseFeatures.Profiler))
        {
            return;
        }

        SelectedServer = Catalog;
        if (Catalog.ProfilerTab is { } Existing)
        {
            QueryTabs.SelectedItem = Existing;
        }
        else
        {
            var Pane = new QueryProfilerPane(Catalog);
            Pane.OpenRequested += Row =>
            {
                if (WorkspaceIdle)
                {
                    AddQuery(Row.Statement, Row.Database, Server: Catalog).Editor.Focus();
                }
            };
            Catalog.ProfilerTab = AddWorkspaceTab("Query Profiler", Pane, TargetServer: Catalog);
            Catalog.ProfilerTab.ToolTip = Catalog.Preferences.TargetName;
        }
    }

    private void OnExplorerMenuOpened(object Sender, RoutedEventArgs E)
    {
        if (Sender is ContextMenu Menu && GetContextNode(Menu) is { } Node)
        {
            bool Enabled = WorkspaceIdle && Node.Server is not null && FindAncestor<ObjectPropertiesPane>(Menu.PlacementTarget)?.Ready != false;
            foreach (var Item in Menu.Items.OfType<MenuItem>())
            {
                DatabaseFeatures Feature = Item.Tag switch
                {
                    "CreateDatabase" => DatabaseFeatures.ObjectChanges,
                    "TableDesigner" => DatabaseFeatures.TableDesigner,
                    "ProcessList" => DatabaseFeatures.ProcessList,
                    "Profiler" => DatabaseFeatures.Profiler,
                    "Security" => DatabaseFeatures.Security,
                    "DatabaseSecurity" => DatabaseFeatures.DatabaseSecurity,
                    "Diagnostics" => DatabaseFeatures.Diagnostics,
                    "ScriptCreate" or "SchemaExport" => DatabaseFeatures.SchemaScripting,
                    _ => DatabaseFeatures.None
                };
                if (Feature != DatabaseFeatures.None)
                {
                    Item.Visibility = Node.Server?.Supports(Feature) == true ? Visibility.Visible : Visibility.Collapsed;
                }
                if (Equals(Item.Tag, "Properties"))
                {
                    Item.Visibility = Node.Server?.Supports(DatabaseFeatures.Properties) == true && ExplorerPropertiesTarget(Node) is not null
                        ? Visibility.Visible : Visibility.Collapsed;
                }
                if (Equals(Item.Tag, "SchemaExport") && Node.Kind is not (ExplorerNodeKind.Database or ExplorerNodeKind.Schema))
                {
                    Item.Visibility = Visibility.Collapsed;
                }
                if (Equals(Item.Tag, "ScriptCreate") && Node is { Kind: ExplorerNodeKind.TableMember, IsIndex: false })
                {
                    Item.Visibility = Visibility.Collapsed;
                }
                if (Equals(Item.Tag, "TablePreview"))
                {
                    Item.Header = Node.Server?.Provider.PreviewMenuLabel;
                }
                if (Equals(Item.Tag, "TableStatistics"))
                {
                    Item.Visibility = CanPreviewTableStatistics(Node) ? Visibility.Visible : Visibility.Collapsed;
                    if (Item.Visibility == Visibility.Visible && Node.Server is { } Server)
                    {
                        Item.Header = ObjectPropertiesPane.TableStatisticsMenuHeader(Server.Provider);
                    }
                }
                Item.IsEnabled = Enabled && (Item.Tag switch
                {
                    "Activate" => !Node.IsActive,
                    "Refresh" => Node.Server?.ExplorerLifetime is not null && ExplorerRefreshTarget(Node) is { IsLoading: false },
                    _ => true
                });
            }
            UpdateExplorerDdlMenu(Menu, Node);
            foreach (var Separator in Menu.Items.OfType<System.Windows.Controls.Separator>())
            {
                var Before = Menu.Items.Cast<object>().TakeWhile(Item => !ReferenceEquals(Item, Separator));
                var After = Menu.Items.Cast<object>().SkipWhile(Item => !ReferenceEquals(Item, Separator)).Skip(1);
                Separator.Visibility = Before.OfType<MenuItem>().Any(Item => Item.Visibility == Visibility.Visible) &&
                    After.OfType<MenuItem>().Any(Item => Item.Visibility == Visibility.Visible)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private void NewExplorerQuery(object Sender, RoutedEventArgs E)
    {
        if (WorkspaceIdle && GetContextNode(Sender) is
            { Kind: ExplorerNodeKind.Server or ExplorerNodeKind.DatabasesFolder or ExplorerNodeKind.Database, Server: { } Server } Node)
        {
            AddQuery("", Node.Kind == ExplorerNodeKind.Database ? Node.Name : null, Server: Server).Editor.Focus();
        }
    }

    private async void ActivateDatabaseFromMenuAsync(object Sender, RoutedEventArgs E)
    {
        if (GetContextNode(Sender) is { Kind: ExplorerNodeKind.Database } Node)
        {
            await ActivateExplorerDatabaseAsync(Node);
        }
    }

    private Task ActivateExplorerDatabaseAsync(ExplorerNode Node)
    {
        if (!WorkspaceIdle || Node.Server is not { } Server)
        {
            return Task.CompletedTask;
        }
        if (ActiveQuery?.Server != Server)
        {
            AddQuery("", Node.Name, Server: Server);
        }
        return ActivateDatabaseAsync(Node.Name);
    }

    private async void ChooseDatabaseAsync(object Sender, SelectionChangedEventArgs E)
    {
        if (!UpdatingDatabaseSelector && Sender is ComboBox { SelectedItem: string Database })
        {
            await ActivateDatabaseAsync(Database);
        }
    }

    private async Task ActivateDatabaseAsync(string Database)
    {
        if (!CanEditDatabase || ActiveQuery is not { Server: { } Options } Query)
        {
            return;
        }

        if (Query.Session is { IsConnected: true } && string.Equals(Query.Database, Database, StringComparison.Ordinal))
        {
            return;
        }
        if (Options.Provider.ReconnectToChangeDatabase &&
            (!ConfirmReleaseTransactions([Query]) || !ConfirmDiscardEdits([Query])))
        {
            UpdateActiveDatabase();
            return;
        }

        await RunOperationAsync(Query, "Changing active database…", async Token =>
        {
            if (Query.Session is { } Session && !Options.Provider.ReconnectToChangeDatabase)
            {
                await Session.ChangeDatabaseAsync(Database, Token);
            }
            else if (Query.Session is not null)
            {
                await ReplaceQuerySessionAsync(Query, Options, Database, Token);
            }
            else
            {
                await OpenSessionAsync(Query, Options, Database, Token);
            }

            Query.Activity = "Active database changed";
            QueueDraftCheckpoint();
        }, RefreshTransaction: true);
    }

    private void SelectExplorerRow(object Sender, MouseButtonEventArgs E)
    {
        if (Sender is FrameworkElement { TemplatedParent: TreeViewItem { Focusable: true } Item })
        {
            Item.Focus();
            Item.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
        }
    }

    private void OnExplorerSelectionChanged(object Sender, RoutedPropertyChangedEventArgs<object> E) =>
        UpdateExplorerActions();

    private void InsertSelect(object Sender, RoutedEventArgs E) =>
        InsertSelectFor(ObjectTree.SelectedItem as ExplorerNode);

    private static ExplorerNode? GetContextNode(object Sender) => GetContextMenu(Sender)?.PlacementTarget switch
    {
        DataGridRow Row => GetPropertiesContextNode(Row),
        FrameworkElement { DataContext: ExplorerNode Node } => Node,
        _ => null
    };

    private static ContextMenu? GetContextMenu(object Sender) =>
        Sender as ContextMenu ?? (Sender as MenuItem)?.Parent as ContextMenu;

    private void InsertSelectFor(ExplorerNode? Node)
    {
        if (Node is { Kind: ExplorerNodeKind.Table or ExplorerNodeKind.View, Item: { } Item, Server: { } Server } &&
            ActiveQuery is { } Query)
        {
            var Target = Query.Server == Server && (!Server.Provider.PreviewRequiresActiveDatabase ||
                Query.Database == Item.DatabaseName)
                ? Query : AddQuery("", Item.DatabaseName, Server: Server);
            Target.InsertSql(Server.Preview(Item));
        }
    }

    private void SelectTopRowsFromMenu(object Sender, RoutedEventArgs E)
    {
        if (WorkspaceIdle && GetContextNode(Sender) is { Server: { } Server, Item: { } Table })
        {
            AddQuery(Server.Preview(Table), Table.DatabaseName, Server: Server).Editor.Focus();
            if (Server.Provider.Dialect.Preview is not null)
            {
                ExecuteQueryCommand.Execute(null, this);
            }
        }
    }

    private async void DesignTableFromMenuAsync(object Sender, RoutedEventArgs E)
    {
        if (!WorkspaceIdle || GetContextNode(Sender) is not { Server: { } Catalog, Item: { } Table } ||
            !Catalog.Supports(DatabaseFeatures.TableDesigner))
        {
            return;
        }

        if (Catalog.DesignerTabs.TryGetValue(Table, out var Existing))
        {
            QueryTabs.SelectedItem = Existing;
            return;
        }

        ITableDesign? Design = null;
        await RunOperationAsync(null, "Loading table design…", async Token =>
        {
            Design = await Catalog.Connection.ReadTableDesignAsync(Table, Token);
            WorkspaceActivity = "Ready";
        });
        if (Design is null || !WorkspaceIdle)
        {
            return;
        }

        var Tab = AddTableDesignerTab(Catalog, Design);
        Catalog.DesignerTabs.Add(Table, Tab);
    }

    private async void CreateTableFromMenuAsync(object Sender, RoutedEventArgs E)
    {
        if (!WorkspaceIdle || GetContextNode(Sender) is not { Server: { } Catalog, DatabaseName: { } Database } Node ||
            !Catalog.Supports(DatabaseFeatures.TableDesigner))
        {
            return;
        }

        ITableDesign? Design = null;
        await RunOperationAsync(null, "Opening table designer…", async Token =>
        {
            Design = await Catalog.Connection.ReadNewTableDesignAsync(Database, Node.Schema, Token);
            WorkspaceActivity = "Ready";
        });
        if (Design is not null && WorkspaceIdle)
        {
            var Tab = AddTableDesignerTab(Catalog, Design);
            ((TableDesignerPane)Tab.Content).TableNameInput.Focus();
        }
    }

    private WorkspaceTabItem AddTableDesignerTab(WorkbayServer Server, ITableDesign Design)
    {
        var Table = Design.Table;
        var Designer = new TableDesignerPane(Design, Server.Provider.TableDesigner!);
        Designer.OpenQueryRequested += Sql =>
        {
            if (WorkspaceIdle)
            {
                AddQuery(Sql, Table.DatabaseName, Server: Server).Editor.Focus();
            }
        };
        string Title = Design.IsNewTable ? $"Create Table · {Table.Schema}" : $"Design · {Table.Name}";
        var Tab = AddWorkspaceTab(Title, Designer, TargetServer: Server);
        Tab.ToolTip = $"{Server.Preferences.TargetName} · {Table.DatabaseName} · {Title}";
        return Tab;
    }

    private async void ExportResultAsync(QueryPane Query, ResultView Result, bool SpreadsheetSafe)
    {
        if (!WorkspaceIdle || Query.Operation is not null || Result.EditsRequireRefresh)
        {
            return;
        }

        var Dialog = new SaveFileDialog { Filter = "CSV files (*.csv)|*.csv", FileName = "query-results.csv", DefaultExt = ".csv" };
        if (Dialog.ShowDialog(this) != true)
        {
            return;
        }

        var FirstPage = Result.FirstPage.Select(Row => Row.Original).ToArray();
        await RunOperationAsync(Query, "Exporting CSV…", async Token =>
        {
            await Task.Run(() => ResultCsv.ExportAsync(Dialog.FileName, Result, FirstPage, Token, SpreadsheetSafe), Token);
            SetActivity(Query, "CSV exported");
        });
    }

    private async Task<IResultEdit?> PrepareResultEditAsync(QueryPane Query, ResultView Result, ResultRow Row, int Ordinal)
    {
        if (!WorkspaceIdle || Query.Server is not { } Server || !Server.Supports(DatabaseFeatures.ResultEditing) ||
            Query.Operation is not null || Query.Session is not { IsConnected: true } Session ||
            Session != Result.Session || Result.Origins is not { } Origins)
        {
            return null;
        }

        IResultEdit? Edit = null;
        await RunOperationAsync(Query, "Checking result column…", async Token =>
        {
            Edit = await Server.Connection.PrepareResultEditAsync(Session, Origins, Row, Ordinal, Token);
            SetActivity(Query, "Ready");
        }, SelectMessagesOnError: false, RefreshTransaction: true);
        if (Edit is null)
        {
            Query.ShowResultHint(Result, Query.Messages.Text);
        }
        return Edit;
    }

    private async Task<ResultRowDraft?> PrepareResultRowActionAsync(QueryPane Query, ResultView Result, ResultGridRow? Row, ResultRowAction Action)
    {
        if (!WorkspaceIdle || Query.Server is not { } Server || Query.Operation is not null ||
            Query.Session is not { IsConnected: true } Session || Session != Result.Session || Result.Origins is not { } Origins)
        {
            return null;
        }

        ResultRowDraft? Draft = null;
        await RunOperationAsync(Query, "Checking source table…", async Token =>
        {
            var Source = Row?.Source;
            if (Action == ResultRowAction.Delete && Source is not null)
            {
                Source = await Task.Run(() => Source.WithFullValues(Origins.Count,
                    Column => Result.TryGetChangedCell(Row!.RowIndex, Column, out var Cell)
                        ? Cell.FullValue : Result.Pages.ReadFullValue(Row!.RowIndex, Column, MaxCharacters: 64 * 1024)), Token);
            }
            Draft = await Server.Connection.PrepareRowActionAsync(Session, Origins, Source, Action, Token);
            SetActivity(Query, "Ready");
        }, SelectMessagesOnError: false, RefreshTransaction: true);
        if (Draft is null)
        {
            Query.ShowResultHint(Result, Query.Messages.Text);
        }
        return Draft;
    }

    private async Task ApplyResultRowActionAsync(QueryPane Query, ResultView Result, ResultRowWrite Write)
    {
        if (!WorkspaceIdle || Query.Operation is not null || Query.Session is not { IsConnected: true } Session ||
            Session != Result.Session || Result.EditsRequireRefresh)
        {
            return;
        }
        bool Applied = false;
        await RunOperationAsync(Query, "Applying row change…", async Token =>
        {
            RecordHistory(Query, Write.Sql);
            Result.EditsRequireRefresh = true;
            await Write.ApplyAsync(Token);
            Applied = true;
            Query.MarkResultChanged(Result);
            Report(Query, "Row change applied", "Row change applied on this query session. Rerun the query to refresh the results.");
        }, IsQuery: true, SelectMessagesOnError: false);
        if (!Applied && Result.EditsRequireRefresh)
        {
            MessageBox.Show(this, Query.Messages.Text, "Row Change", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async Task<IReadOnlyDictionary<IResultUpdate, ResultRow?>> ApplyResultEditsAsync(
        QueryPane Query, ResultView Result, IReadOnlyList<IResultUpdate> Updates)
    {
        if (!WorkspaceIdle || Query.Server is not { } Server || !Server.Supports(DatabaseFeatures.ResultEditing) ||
            Server.Provider.ResultEdits is not { } Edits ||
            Query.Operation is not null || Query.Session is not { IsConnected: true } Session ||
            Session != Result.Session || Result.EditsRequireRefresh)
        {
            Report(Query, "Updates unavailable", "The original query session is unavailable for editing.");
            return new Dictionary<IResultUpdate, ResultRow?>();
        }

        var Applied = new Dictionary<IResultUpdate, ResultRow?>(Updates.Count);
        await RunOperationAsync(Query, "Applying updates…", async Token =>
        {
            RecordHistory(Query, Edits.Script(Updates));
            bool PendingInTransaction;
            try
            {
                PendingInTransaction = await Server.Connection.ApplyResultUpdatesAsync(Session, Updates,
                    Update => Applied.Add(Update, null), (Update, Row) => Applied[Update] = Row, Token);
            }
            catch (ResultUpdateOutcomeException)
            {
                Result.EditsRequireRefresh = true;
                throw;
            }
            string Count = $"{Applied.Count:N0} {(Applied.Count == 1 ? "row" : "rows")}";
            string TransactionNote = PendingInTransaction ? " Changes are pending in the current transaction." : "";
            Report(Query, $"{Count} updated", $"{Count} updated.{TransactionNote}");
        }, IsQuery: true, SelectMessagesOnError: false);
        if (Applied.Count > 0 && Applied.Count < Updates.Count)
        {
            string Message = $"{Applied.Count:N0} of {Updates.Count:N0} row updates completed before processing stopped.";
            Report(Query, "Updates partially applied", $"{Message}{Environment.NewLine}{Query.Messages.Text}", Query.SessionLost);
        }
        else if (Applied.Values.Any(Row => Row is null))
        {
            string Count = $"{Applied.Count:N0} {(Applied.Count == 1 ? "row" : "rows")} updated";
            Report(Query, Count, $"{Count}.{Environment.NewLine}{Query.Messages.Text}", Query.SessionLost);
        }
        return Applied;
    }

    private bool ConfirmDiscardEdits(IEnumerable<QueryPane> Queries) =>
        !Queries.Any(Query => Query.HasPendingEdits) || RequestDiscardResultEditsConfirmation();

    private bool ConfirmDiscardResultEdits() =>
        MessageBox.Show(this, "Discard the pending result edits and continue?", "Pending Result Edits",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void CanExecuteQuery(object Sender, CanExecuteRoutedEventArgs E) => E.CanExecute = CanExecuteInActiveTab;

    private void CanExplainQuery(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = CanExecuteInActiveTab && ActiveQuery?.Server?.Supports(DatabaseFeatures.ExecutionPlans) == true;

    private async void OnExecuteQueryAsync(object Sender, ExecutedRoutedEventArgs E) => await ExecuteQueryAsync();

    private void CanRunPreview(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = CanExecuteInActiveTab && ActiveQuery?.Server?.Connection.SupportsQueryPreview == true;

    private async void OnRunPreviewAsync(object Sender, ExecutedRoutedEventArgs E) => await ExecuteQueryAsync(Preview: true);

    private async Task ExecuteQueryAsync(bool WithActualPlan = false, CurrentStatement? CurrentStatementArgument = null, bool Preview = false)
    {
        if (!CanExecuteInActiveTab || ActiveQuery is not { Server: { } Options } Query ||
            (WithActualPlan && !Options.Supports(DatabaseFeatures.ExecutionPlans)))
        {
            return;
        }

        var Editor = Query.Editor;
        string Document = Editor.Text;
        long TextRevision = Editor.TextRevision;
        var Source = CurrentStatementArgument?.Range ?? (Editor.SelectionLength > 0
            ? new SqlTextSpan(Editor.SelectionStart, Editor.SelectionLength) : new SqlTextSpan(0, Document.Length));
        string Sql = Document[Source.Start..Source.End];
        if (string.IsNullOrWhiteSpace(Sql))
        {
            Report(Query, "Editor is empty", "Enter a query or select the text you want to execute.", ShowMessages: true);
            Query.Editor.Focus();
            return;
        }

        var SettingsValue = Settings;
        long ContextRevision = Query.ExecutionContextRevision;
        var OriginalSession = Query.Session;
        string? OriginalDatabase = Query.Database;
        int FirstLine = QueryPane.GetSourceLine(Document.AsSpan(0, Source.Start));
        bool RequiresConfirmation;
        string HistorySql = Sql;
        string ExecutedSql = Sql;
        try
        {
            if (Preview)
            {
                var BoundedSql = await Task.Run(() => Options.Connection.BoundedPreviewSql(Sql, SettingsValue.DefaultSelectLimit, FirstLine));
                if (BoundedSql is null)
                {
                    Report(Query, "Preview unavailable", "Run Preview requires one SELECT without an existing row limit. Use Execute for other SQL.",
                        ShowMessages: true);
                    return;
                }
                ExecutedSql = HistorySql = BoundedSql;
            }
            if (WithActualPlan)
            {
                HistorySql = Options.Connection.ActualPlanHistorySql(Sql, Query.Session?.ServerVersion ?? Options.Version);
            }
            RequiresConfirmation = SettingsValue.ConfirmUnsafeUpdates &&
                await Options.Connection.RequiresConfirmationAsync(Sql, Options.Version, FirstLine);
        }
        catch (InvalidOperationException Exception)
        {
            Report(Query, "Script could not be submitted", Exception.Message, ShowMessages: true);
            return;
        }
        if (!CanSubmit())
        {
            return;
        }
        if (RequiresConfirmation && !RequestUnsafeSqlConfirmation())
        {
            SetActivity(Query, "Execution cancelled");
            return;
        }
        if (!ConfirmDiscardEdits([Query]) || !CanSubmit())
        {
            return;
        }

        Query.ClearOutput(WithActualPlan ? "Waiting for the actual plan…" : "Waiting for result sets…");
        Query.Editor.ResetCompletion();
        Query.RevealOutput();
        if (CurrentStatementArgument is { } Run)
        {
            Query.Editor.ShowExecutedStatement(Run.Range);
        }
        string Running = CurrentStatementArgument is not null ? $"Executing statement at line {FirstLine:N0}…" :
            WithActualPlan ? "Executing with actual plan…" : "Executing…";
        await RunOperationAsync(Query, Running, async Token =>
        {
            if (OriginalSession is null)
            {
                await OpenSessionAsync(Query, Options, OriginalDatabase, Token);
            }

            var Session = OriginalSession ?? Query.Session!;
            var Timer = Stopwatch.StartNew();
            Token.ThrowIfCancellationRequested();
            RecordHistory(Query, HistorySql);
            // Buffered reads and value conversion can complete synchronously in the connector.
            var Publish = Query.CreateResultPublisher(ExecutedSql == Sql ? Source : default, TextRevision);
            QuerySummary? Summary;
            ExecutionPlan? Plan = null;
            string? PlanNotice = null;
            bool ChangesSchema = false;
            bool MayRollBack = false;
            try
            {
                Summary = await Task.Run(async () =>
                {
                    ChangesSchema = Options.Provider.Dialect.MayChangeSchema(ExecutedSql);
                    MayRollBack = ScriptMayRollBack(Options.Provider, ExecutedSql, Token);
                    if (WithActualPlan)
                    {
                        var Captured = await Options.Connection.CaptureActualPlanAsync(
                            Session, Sql, Publish, SettingsValue.DefaultSelectLimit, FirstLine, Token, Query.ValueStore);
                        Plan = Captured.Plan;
                        PlanNotice = Captured.Notice;
                        return Captured.Summary;
                    }
                    return await Options.Connection.ExecuteAsync(Session, ExecutedSql, Publish, Token, SettingsValue.DefaultSelectLimit, FirstLine, Query.ValueStore);
                }, Token);
            }
            finally
            {
                if (MayRollBack)
                {
                    Query.InvalidateTransactionResults("The script may have rolled back these results.");
                }
                if (ChangesSchema)
                {
                    InvalidateCompletionMetadata(Options);
                }
            }

            if (Summary is null)
            {
                if (Plan is not null)
                {
                    ShowCapturedPlan(Query, Plan);
                }
                Report(Query, "Actual execution plan ready", $"{Options.Name} returned its measured plan in {Timer.Elapsed.TotalSeconds:F2} s.");
                return;
            }

            string Message = $"Completed in {Timer.Elapsed.TotalSeconds:F2} s. " +
                $"Read {Summary.RowsRead:N0} rows across {Summary.ResultSetCount:N0} result sets.";
            if (Preview)
            {
                Message += $" Run Preview applied a server-side limit of {SettingsValue.DefaultSelectLimit:N0} rows.";
            }
            if (CurrentStatementArgument is not null)
            {
                Message = $"Statement at line {FirstLine:N0}. {Message}";
            }
            if (Summary.RowsAffected is long Affected)
            {
                Message += $" Rows affected: {Affected:N0}.";
            }

            if (Summary.PreviewLimited)
            {
                Message += " The grid shortened some columns or large cell values.";
            }
            if (Summary.RowsRetained is { } Retained)
            {
                Message += $" Preview and CSV retained {Retained:N0} of {Summary.RowsRead:N0} rows.";
            }
            if (Query.ResultStorageLimitReached)
            {
                Message += " The local result storage limit was reached. Some rows were omitted from the grid and CSV.";
            }

            if (Token.IsCancellationRequested)
            {
                Message += " The server reported completion after cancellation was requested.";
            }

            if (PlanNotice is not null)
            {
                Message += $" {PlanNotice}";
            }
            if (Plan is not null)
            {
                ShowCapturedPlan(Query, Plan);
            }

            string Activity = Summary.PreviewLimited || Summary.RowsRetained is not null || Query.ResultStorageLimitReached ? "Completed · preview limited" :
                Plan is not null ? "Actual execution plan ready" : WithActualPlan ? "Completed · no actual plan" : "Completed";
            Report(Query, Activity, AppendQueryMessages(Query, Message), !Query.HasResults && Plan is null);
        }, IsQuery: true);

        bool CanSubmit()
        {
            if (!CanExecuteInActiveTab || ActiveQuery != Query || !IsSqlCurrent())
            {
                return false;
            }
            if (Query.Server == Options && Query.ExecutionContextRevision == ContextRevision)
            {
                return true;
            }
            SetActivity(Query, "Connection changed. Run the query again.");
            return false;
        }

        bool IsSqlCurrent() => Editor.TextRevision == TextRevision &&
            (CurrentStatementArgument is { } Captured ? Captured.IsCurrent(Editor) :
                Editor.SelectionLength == 0 ? Source.Length == Document.Length :
                Editor.SelectionStart == Source.Start && Editor.SelectionLength == Source.Length);
    }

    private async void ExplainQueryAsync(object Sender, ExecutedRoutedEventArgs E)
    {
        if (!CanExecuteInActiveTab || ActiveQuery is not { Server: { } Options } Query ||
            !Options.Supports(DatabaseFeatures.ExecutionPlans))
        {
            return;
        }

        string Sql = Query.SelectedSql;
        if (string.IsNullOrWhiteSpace(Sql))
        {
            SetActivity(Query, "Enter SQL to explain");
            Query.Editor.Focus();
            return;
        }
        if (!ConfirmDiscardEdits([Query]))
        {
            return;
        }

        int RowLimit = Settings.DefaultSelectLimit;
        Query.ClearOutput($"Waiting for {Options.Name}'s estimated plan…");
        Query.Editor.ResetCompletion();
        Query.RevealOutput();
        await RunOperationAsync(Query, "Explaining…", async Token =>
        {
            if (Query.Session is null)
            {
                await OpenSessionAsync(Query, Options, Query.Database, Token);
            }

            var Plan = await Task.Run(() => Options.Connection.ExplainAsync(Query.Session!, Sql, RowLimit, Token), Token);
            RecordHistory(Query, Options.Connection.EstimatedPlanHistorySql(Sql));
            ShowCapturedPlan(Query, Plan);
            Report(Query, "Execution plan ready", $"{Options.Name} returned its estimated execution plan.");
        }, IsQuery: true);
    }

    private bool ConfirmUnsafeSql() =>
        MessageBox.Show(this, "This SQL may change or delete every row in a table, or drop database objects. Run it?",
            "SAFE UPDATES", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private static async Task OpenSessionAsync(
        QueryPane Query, WorkbayServer Options, string? Database, CancellationToken Token)
    {
        var Session = await Options.ConnectAsync(Database, Token);
        SetQuerySession(Query, Session);
    }

    private static void SetQuerySession(QueryPane Query, IDatabaseSession Session)
    {
        Query.Database = NormalizeDatabase(Session.CurrentDatabase);
        Query.SessionLost = false;
        Query.Transaction = TransactionState.None;
        Query.HasExecutedOnSession = false;
        Query.Session = Session;
    }

    private static string? NormalizeDatabase(string? Database) => string.IsNullOrEmpty(Database) ? null : Database;

    private void CanCancelOperation(object Sender, CanExecuteRoutedEventArgs E) =>
        E.CanExecute = !IsClosing && ActiveOperation?.CanCancel == true;

    private void CancelOperation(object Sender, ExecutedRoutedEventArgs E)
    {
        if (!IsClosing && ActiveOperation is { CanCancel: true } Operation)
        {
            Operation.Cancel();
            SetActivity(ActiveQuery?.Operation == Operation ? ActiveQuery : null, "Cancellation requested…");
        }
    }

    private async Task RunOperationAsync(
        QueryPane? Query, string Activity, Func<CancellationToken, Task> Work, bool IsQuery = false, bool CanCancel = true,
        bool SelectMessagesOnError = true, bool RefreshTransaction = false)
    {
        if (!WorkspaceIdle || Query?.Operation is not null)
        {
            return;
        }

        QueryPane? MessageTarget = Query ?? ActiveQuery;
        var Operation = new RunningOperation(CanCancel, IsQuery);
        if (Query is null)
        {
            WorkspaceOperation = Operation;
        }
        else
        {
            Query.Operation = Operation;
        }

        SetActivity(Query, Activity);
        UpdateWorkspace();
        try
        {
            await Work(Operation.Token);
        }
        catch (OperationCanceledException) when (Operation.Token.IsCancellationRequested)
        {
            ReportOperationError(Query, MessageTarget, "Cancelled",
                IsQuery ? "Query cancelled. Results from the batch may be partial." : "Operation cancelled.", IsQuery, SelectMessagesOnError);
        }
        catch (Exception ExceptionValue)
        {
            var (Label, Error) = DatabaseProviders.DescribeError(ExceptionValue, Query?.Provider);
            ReportOperationError(Query, MessageTarget, Label, Error, IsQuery, SelectMessagesOnError);
        }
        finally
        {
            try
            {
                await Operation.FinishCancellationAsync();
            }
            catch (AggregateException)
            {
                MessageTarget?.Messages.AppendText(Environment.NewLine + "A cancellation callback failed.");
            }

            if (Query is null)
            {
                WorkspaceOperation = null;
                if (MessageTarget is { Operation: null })
                {
                    MessageTarget.Activity = WorkspaceActivity;
                }
            }
            else
            {
                Query.HasExecutedOnSession |= IsQuery && Query.Session is not null;
                if (IsQuery || RefreshTransaction)
                {
                    await RefreshTransactionAsync(Query);
                }
                if (Query.Session is { IsConnected: false })
                {
                    Query.SessionLost = true;
                    await ReleaseSessionAsync(Query);
                }
                else if (Query.Session is { } Session)
                {
                    string? Database = NormalizeDatabase(Session.CurrentDatabase);
                    if (Database != Query.Database)
                    {
                        Query.Database = Database;
                        QueueDraftCheckpoint();
                    }
                }

                Query.Operation = null;
                if (IsQuery)
                {
                    Query.FinishQuery();
                }
            }

            Operation.Complete();
            UpdateWorkspace();
        }
    }

    private void ReportOperationError(
        QueryPane? Query, QueryPane? MessageTarget, string Label, string Error, bool IsQuery, bool SelectMessages)
    {
        if (Query?.Session is { IsConnected: false })
        {
            SelectMessages = true;
            Label = "Query tab disconnected";
            string Outcome = IsQuery ? $" The server outcome is unknown.{Environment.NewLine}" : Environment.NewLine;
            Error = $"The {Query.Server?.Name ?? "database"} session was lost. Use Connect to open a new session for this tab.{Outcome}{Error}";
        }

        SetActivity(Query, Label);
        if (MessageTarget is not null && (Query is not null || MessageTarget.Operation is null))
        {
            MessageTarget.ShowMessage(IsQuery ? AppendQueryMessages(MessageTarget, Error) : Error, SelectMessages);
        }
    }

    private static string AppendQueryMessages(QueryPane Query, string Outcome) =>
        string.IsNullOrWhiteSpace(Query.Messages.Text) ? Outcome : Query.Messages.Text.TrimEnd() + Environment.NewLine + Outcome;

    private void Report(QueryPane Query, string Activity, string Message, bool ShowMessages = false)
    {
        SetActivity(Query, Activity);
        Query.ShowMessage(Message, ShowMessages);
    }

    private void SetActivity(QueryPane? Query, string Text)
    {
        if (Query is null)
        {
            WorkspaceActivity = Text;
        }
        else
        {
            Query.Activity = Text;
        }

        UpdateActivity();
    }

    private void UpdateActivity()
    {
        var Query = ActiveQuery;
        ActivityStatus.Text = IsClosing ? "Closing…" :
            Query?.Operation is null && WorkspaceOperation is not null ? WorkspaceActivity :
            Query?.Operation is not null ? Query.Activity : DraftSaveError ?? Query?.Activity ?? WorkspaceActivity;
        ActivityProgress.Visibility = ActiveOperation is null ? Visibility.Collapsed : Visibility.Visible;
        SettingsMenuItem.IsEnabled = WorkspaceIdle;
        QueryProfilerMenuItem.IsEnabled = WorkspaceIdle && (CurrentServer ?? SelectedServer)?.Supports(DatabaseFeatures.Profiler) == true;
        WordWrapButton.IsEnabled = WordWrapMenuItem.IsEnabled = !IsClosing;
        UpdateExecutionElapsed();
        CommandManager.InvalidateRequerySuggested();
    }

    private void UpdateExecutionElapsed()
    {
        if (ActiveQuery?.Operation is { IsQuery: true } Operation)
        {
            var Elapsed = Operation.Elapsed;
            ExecutionElapsed.Text = $"{(long)Elapsed.TotalHours:D2}:{Elapsed.Minutes:D2}:{Elapsed.Seconds:D2}";
            ExecutionElapsed.Visibility = Visibility.Visible;
            if (!ExecutionClock.IsEnabled)
            {
                ExecutionClock.Start();
            }
        }
        else
        {
            ExecutionElapsed.Visibility = Visibility.Collapsed;
            ExecutionClock.Stop();
        }
    }

    private void UpdateWorkspace()
    {
        var Query = ActiveQuery;
        Query?.InitializeView();
        foreach (TabItem Item in QueryTabs.Items)
        {
            Item.Tag = Item.Content is QueryPane { Operation: not null };
        }

        var CurrentServerValue = CurrentServer;
        DatabaseEngine? Engine = CurrentServerValue?.Engine ?? (Query?.Target is not null ? Query.Engine : null);
        ConnectionEngineIcon.Tag = Engine is { } Value ? DatabaseProviders.Get(Value).Icon : null;
        ConnectionEngineIcon.Visibility = Engine is not null ? Visibility.Visible : Visibility.Collapsed;
        if (CurrentServerValue is { } Server)
        {
            string Context = (QueryTabs.SelectedItem as TabItem)?.Content switch
            {
                ProcessListPane => "Process List",
                QueryProfilerPane => "Query Profiler",
                QueryPane { SessionLost: true } => "Query tab disconnected",
                _ => Query?.Database ?? "No active database"
            };
            ConnectionStatus.Text = $"{Server.ConnectionLabel}   ·   {Server.Name} {Server.Version}   ·   {Context}";
        }
        else
        {
            ConnectionStatus.Text = Query?.TargetLabel is { } Target ? $"Disconnected · {Query.EngineName} · {Target}" : "Disconnected";
        }

        UpdateExplorerActions();
        UpdateActiveServer();
        UpdateActiveDatabase();
        if (Query is not null)
        {
            UpdateTransactionPanel(Query);
        }
        UpdateResultsToggle();
        UpdateActivity();
    }

    private void UpdateExplorerActions()
    {
        RefreshButton.IsEnabled = WorkspaceIdle && Servers.Count > 0;
        ObjectTree.IsEnabled = Servers.Count > 0 && !IsClosing;
        UpdateExplorerSearch();
        InsertSelectButton.IsEnabled = !IsClosing && ActiveQuery is not null &&
            ObjectTree.SelectedItem is ExplorerNode { Kind: ExplorerNodeKind.Table or ExplorerNodeKind.View };
    }

    private void UpdateActiveDatabase()
    {
        string? Database = ActiveQuery?.Database;
        var Node = Database is null ? null : ActiveQuery?.Server?.DatabaseNodes.GetValueOrDefault(Database);
        if (!ReferenceEquals(Node, ActiveDatabaseNode))
        {
            ActiveDatabaseNode?.IsActive = false;
            ActiveDatabaseNode = Node;
            Node?.IsActive = true;
        }

        ActiveDatabaseBox.IsEnabled = CanEditDatabase;
        var Choices = CurrentServer?.DatabaseNodes.Keys.ToArray() ?? [];
        bool SameChoices = ActiveDatabaseBox.ItemsSource is IEnumerable<string> Current && Current.SequenceEqual(Choices, StringComparer.Ordinal);
        if (SameChoices && Equals(ActiveDatabaseBox.SelectedItem, Database))
        {
            return;
        }
        UpdatingDatabaseSelector = true;
        try
        {
            if (!SameChoices)
            {
                ActiveDatabaseBox.ItemsSource = Choices;
            }
            ActiveDatabaseBox.SelectedItem = Database;
        }
        finally
        {
            UpdatingDatabaseSelector = false;
        }
    }

    private static async Task ReleaseSessionAsync(QueryPane Query)
    {
        Query.CommitActiveEdit();
        var Session = Query.Session;
        Query.Session = null;
        if (Session is not null)
        {
            if (Session is ITransactionSession && MayHaveOpenTransaction(Query))
            {
                Query.InvalidateTransactionResults(Session.IsConnected && Query.Transaction != TransactionState.Unknown
                    ? "The session closed with an open transaction." : "The session's transaction outcome is unknown.");
            }
            try
            {
                await Session.DisposeAsync();
            }
            catch (Exception Error)
            {
                Query.InitializeView();
                Query.Messages.AppendText(Environment.NewLine + $"Error while releasing the connection: {Error.Message}");
            }
        }
    }

    private async Task DisconnectServerAsync(WorkbayServer Server)
    {
        CancelExplorerLoads(Server);
        var ToolTabs = WorkspaceTabs.OfType<WorkspaceTabItem>().Where(Tab => Tab.Server == Server).ToArray();
        foreach (var Tab in ToolTabs)
        {
            await ReleaseTabAsync(Tab);
            RemoveWorkspaceTab(Tab);
        }
        foreach (var Query in Queries.Where(Query => Query.Server == Server).ToArray())
        {
            await ReleaseSessionAsync(Query);
            Query.SessionLost = false;
            Query.Activity = "Disconnected";
            Query.DetachServer();
        }
        Servers.Remove(Server);
        Server.DisposeConnection();
        QueueDraftCheckpoint();
        if (SelectedServer == Server)
        {
            SelectedServer = Servers.LastOrDefault();
        }
        ShowExplorerServers();
    }

    private async Task DisconnectWorkspaceAsync()
    {
        foreach (var Server in Servers.ToArray())
        {
            await DisconnectServerAsync(Server);
        }
    }

    private void ShowExplorerServers()
    {
        ObjectTree.ItemsSource = Servers.Select(Server => Server.Root).OfType<ExplorerNode>().ToArray();
        ExplorerHint.Visibility = Servers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InvalidateCompletionMetadata(WorkbayServer Server)
    {
        Server.Completion = Server.Provider.SupportsSqlCompletion ? new SqlCompletionCatalog(Server, Server.DatabaseNodes.Keys.ToArray()) : null;
        foreach (var Query in Queries.Where(Query => Query.Server == Server))
        {
            Query.ResetEditorCompletion();
        }
        UpdateExplorerSearch();
    }

    private async void OnClosingAsync(object? Sender, CancelEventArgs E)
    {
        if (AllowClose)
        {
            return;
        }

        E.Cancel = true;
        if (IsClosing || !ConfirmDiscardEdits(Queries))
        {
            return;
        }

        if (DraftRevision == SavedDraftRevision && DraftWrites.IsCompleted && Servers.Count == 0 &&
            WorkspaceOperation is null && History.PendingWrites.IsCompleted && SettingsWrites.IsCompleted &&
            Queries.All(Query => Query.Session is null && Query.Operation is null))
        {
            E.Cancel = false;
            return;
        }

        IsClosing = true;
        QueryTabs.IsEnabled = false;
        DraftDebounce.Stop();
        var Operations = Queries.Select(Query => Query.Operation).Append(WorkspaceOperation).OfType<RunningOperation>().ToArray();
        foreach (var Operation in Operations)
        {
            Operation.Cancel();
        }

        UpdateWorkspace();
        await Dispatcher.Yield(DispatcherPriority.Background);
        await Task.WhenAll(Operations.Select(Operation => Operation.Completion));
        if (!ConfirmReleaseTransactions(Queries))
        {
            IsClosing = false;
            QueryTabs.IsEnabled = true;
            QueueDraftCheckpoint();
            UpdateWorkspace();
            return;
        }
        await SaveQueryDraftsAsync();
        if (DraftSaveError is { } Error &&
            MessageBox.Show(this, $"{Error}{Environment.NewLine}{Environment.NewLine}Close without saving the latest query drafts?",
                "Query drafts", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            IsClosing = false;
            QueryTabs.IsEnabled = true;
            UpdateWorkspace();
            return;
        }

        TrackDrafts = false;
        await Task.WhenAll(History.PendingWrites, SettingsWrites);
        await DisconnectWorkspaceAsync();
        AllowClose = true;
        Close();
    }

    protected override void OnClosed(EventArgs E)
    {
        foreach (var Server in Servers)
        {
            CancelExplorerLoads(Server);
        }
        ExecutionClock.Stop();
        DraftDebounce.Stop();
        DraftStore.Dispose();
        foreach (var Query in Queries)
        {
            Query.ReleaseResultStorage();
        }
        base.OnClosed(E);
    }
}
