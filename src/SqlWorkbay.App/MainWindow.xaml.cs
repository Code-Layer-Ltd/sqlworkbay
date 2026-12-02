using System.ComponentModel;
using System.Data.Common;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using MySqlConnector;
using SqlWorkbay.Core;
using SqlWorkbay.MySql;
using SqlWorkbay.SqlServer;
using Microsoft.Data.SqlClient;

namespace SqlWorkbay.App;

public partial class MainWindow : Window
{
    public static RoutedUICommand ConnectCommand { get; } = new("Connect", nameof(ConnectCommand), typeof(MainWindow));
    public static RoutedUICommand DisconnectCommand { get; } = new("Disconnect", nameof(DisconnectCommand), typeof(MainWindow));
    public static RoutedUICommand NewQueryCommand { get; } = new("New Query", nameof(NewQueryCommand), typeof(MainWindow));
    public static RoutedUICommand CloseQueryCommand { get; } = new("Close Tab", nameof(CloseQueryCommand), typeof(MainWindow));
    public static RoutedUICommand ToggleResultsCommand { get; } = new("Toggle Results Pane", nameof(ToggleResultsCommand), typeof(MainWindow));
    public static RoutedUICommand ExecuteQueryCommand { get; } = new("Execute query", nameof(ExecuteQueryCommand), typeof(MainWindow));
    public static RoutedUICommand ExplainQueryCommand { get; } = new("Explain query", nameof(ExplainQueryCommand), typeof(MainWindow));
    public static RoutedUICommand CancelOperationCommand { get; } = new("Cancel operation", nameof(CancelOperationCommand), typeof(MainWindow));

    private readonly ConnectionPreferencesFile _preferencesFile;
    private readonly LocalJsonFile<WorkbaySettings> _settingsFile;
    private readonly QueryHistory _history;
    private readonly Func<bool> _confirmUnsafeSql;
    private readonly Func<bool> _confirmDiscardResultEdits;
    private readonly DispatcherTimer _executionClock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly ObservableCollection<TabItem> _workspaceTabs = [];
    private WorkbaySettings _settings = new();
    private WorkbaySettings? _pendingSettings;
    private Task _settingsWrites = Task.CompletedTask;
    private string? _settingsSaveError;
    private readonly List<WorkbayServer> _servers = [];
    private readonly LocalJsonFile<ConnectionPreferences[]> _profilesFile;
    private ConnectionPreferences[] _profiles = [];
    private WorkbayServer? _selectedServer;
    private ExplorerNode? _activeDatabaseNode;
    private ConnectionPreferences? _lastConnection;
    private TabItem? _settingsTab;
    private TabItem? _historyTab;
    private RunningOperation? _workspaceOperation;
    private string _workspaceActivity = "Ready";
    private int _queryNumber;
    private bool _updatingDatabaseSelector;
    private bool _connectionPromptOpen;
    private bool _closing;
    private bool _allowClose;

    public MainWindow() : this(UserDataDirectory.Open())
    {
    }

    internal MainWindow(UserDataDirectory data) : this(Path.Combine(data.DirectoryPath, UserDataDirectory.ConnectionFile),
        openConnectionOnLoad: true, draftDirectory: Path.Combine(data.DirectoryPath, UserDataDirectory.QueryDraftsFolder))
    {
        if (data.MigrationError is { } error)
        {
            ReportStartupIssue("User data import incomplete", error);
        }
    }

    internal MainWindow(string connectionPath, Func<bool>? confirmUnsafeSql = null, bool openConnectionOnLoad = false,
        Func<bool>? confirmDiscardResultEdits = null, Func<string, MessageBoxResult>? confirmCloseQueryDocument = null,
        string? draftDirectory = null, Func<bool, bool>? confirmEndTransaction = null)
    {
        _preferencesFile = new ConnectionPreferencesFile(connectionPath);
        string settingsDirectory = Path.GetDirectoryName(Path.GetFullPath(connectionPath))!;
        _profilesFile = new LocalJsonFile<ConnectionPreferences[]>(Path.Combine(settingsDirectory, UserDataDirectory.ProfilesFile),
            ConnectionPreferencesFile.JsonOptions);
        _settingsFile = new LocalJsonFile<WorkbaySettings>(Path.Combine(settingsDirectory, UserDataDirectory.SettingsFile));
        _history = new QueryHistory(Path.Combine(settingsDirectory, UserDataDirectory.HistoryFile));
        _confirmUnsafeSql = confirmUnsafeSql ?? ConfirmUnsafeSql;
        _confirmDiscardResultEdits = confirmDiscardResultEdits ?? ConfirmDiscardResultEdits;
        _confirmCloseQueryDocument = confirmCloseQueryDocument ?? ConfirmCloseQueryDocument;
        _confirmEndTransaction = confirmEndTransaction ?? ConfirmEndTransaction;
        _draftStore = new QueryDraftStore(draftDirectory ?? Path.Combine(settingsDirectory, "query-drafts"));
        InitializeComponent();
        InitializeToolbar();
        QueryTabs.ItemsSource = _workspaceTabs;
        _executionClock.Tick += (_, _) => UpdateExecutionElapsed();
        ObjectTree.AddHandler(TreeViewItem.ExpandedEvent, new RoutedEventHandler(ExpandExplorerNode));
        string? connectionSettingsError = null;
        try
        {
            _lastConnection = _preferencesFile.Load();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            connectionSettingsError = $"Could not load the last connection. {exception.Message}";
        }
        try
        {
            _profiles = (_profilesFile.Load() ?? []).Where(profile => profile is { ProfileId: not null, Name.Length: > 0 } &&
                ConnectionPreferencesFile.IsValid(profile)).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            connectionSettingsError ??= $"Could not load connection profiles. {exception.Message}";
        }
        RestoreQueryDocuments();
        if (connectionSettingsError is not null)
        {
            ReportStartupIssue("Connection settings unavailable", connectionSettingsError);
        }

        try
        {
            var settings = _settingsFile.Load();
            if (settings is not null && (settings.DefaultSelectLimit <= 0 || !Enum.IsDefined(settings.Theme)))
            {
                throw new JsonException("Check the theme and default SELECT row limit in settings.json.");
            }

            _settings = settings ?? _settings;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            ReportStartupIssue("Query settings unavailable", $"Using default settings. {exception.Message}");
        }

        WorkbayThemes.Apply(_settings.Theme);
        ApplyToolbarLayout();
        ApplyWordWrap();
        WrapWorkspaceTabs = _settings.WrapWorkspaceTabs;
        UpdateWorkspace();
        if (openConnectionOnLoad)
        {
            Loaded += OpenStartupConnection;
        }
    }

    private QueryPane? ActiveQuery => (QueryTabs?.SelectedItem as TabItem)?.Content as QueryPane;
    private WorkbayServer? CurrentServer => ActiveQuery is { } query ? query.Server :
        (QueryTabs?.SelectedItem as WorkspaceTabItem)?.Server ?? _selectedServer;
    private IEnumerable<QueryPane> Queries => _workspaceTabs.Select(tab => tab.Content).OfType<QueryPane>();
    private bool WorkspaceIdle => _workspaceOperation is null && !_closing;
    private RunningOperation? ActiveOperation => ActiveQuery?.Operation ?? _workspaceOperation;

    private bool CanEditDatabase =>
        WorkspaceIdle && ActiveQuery is { Operation: null, Server: not null };

    private bool CanExecuteInActiveTab =>
        WorkspaceIdle && ActiveQuery is { Operation: null, SessionLost: false, Server: not null };

    private bool CanConnectNow =>
        WorkspaceIdle && !_connectionPromptOpen && ActiveQuery?.Operation is null;

    private bool CanDisconnectNow =>
        WorkspaceIdle && CurrentServer is { } server && Queries.All(query => query.Server != server || query.Operation is null);

    private void CanConnect(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = CanConnectNow;

    private async void ConnectToServer(object sender, ExecutedRoutedEventArgs e) =>
        await ConnectAsync(ActiveQuery);

    private async Task ConnectAsync(QueryPane? active, bool changeActiveServer = false,
        (ConnectionPreferences Preferences, string Message)? startupFailure = null)
    {
        if (!CanConnectNow)
        {
            return;
        }

        if (!changeActiveServer && active is { SessionLost: true, Server: { } reconnectServer })
        {
            await ReconnectQueryAsync(active, reconnectServer);
            return;
        }

        var previous = startupFailure?.Preferences ?? GetPreviousConnection(active);
        if (previous is not null && active is { Server: null, Target: not null, Database: { } draftDatabase } &&
            (previous.Database.Length == 0 || DatabaseProviders.Get(previous.Engine).ReconnectToChangeDatabase))
        {
            previous = previous with { Database = draftDatabase };
        }
        string? reconnectTarget = !changeActiveServer && active is { Server: null } ? active.Target : null;
        var dialog = new ConnectionDialog(previous, _profiles, active?.Engine, reconnectTarget, startupFailure?.Message) { Owner = this };
        bool? accepted;
        _connectionPromptOpen = true;
        try
        {
            accepted = dialog.ShowDialog();
        }
        finally
        {
            _connectionPromptOpen = false;
        }
        if (accepted != true || dialog.Connection is not { } connection)
        {
            return;
        }

        var (request, catalog, session) = connection;
        bool sessionAttached = false;
        try
        {
            await RunOperationAsync(null, "Loading connection…", FinishConnectionAsync);
        }
        finally
        {
            if (!sessionAttached)
            {
                await session.DisposeAsync();
            }
        }

        async Task FinishConnectionAsync(CancellationToken token)
        {
            bool matches = active is { Server: null } && MatchesTarget(active, catalog);
            var (databases, explorerError) = await LoadConnectionDatabasesAsync(catalog, token);

            token.ThrowIfCancellationRequested();
            string? settingsError = await SaveConnectionAsync(request, token);
            token.ThrowIfCancellationRequested();
            catalog.Version = session.ServerVersion;
            string? database = NormalizeDatabase(session.CurrentDatabase);
            catalog.Database = database;
            _servers.Add(catalog);
            _selectedServer = catalog;
            var query = active is not null && (changeActiveServer || active.Server is null && (matches || active.Target is null))
                ? active : AddQuery("", database, server: catalog);
            await SetQueryServerAsync(query, catalog, session);
            sessionAttached = true;
            if (!changeActiveServer)
            {
                foreach (var pane in Queries.Where(pane => pane.Server is null && MatchesTarget(pane, catalog)).ToArray())
                {
                    pane.Database ??= database;
                    pane.AttachServer(catalog);
                    pane.Activity = "Ready";
                    pane.ClearOutput();
                }
            }

            query.Activity = "Ready";
            ShowDatabases(catalog, databases ?? [], databases is null ? "Use Refresh to load databases." : null);

            string message = $"Connected to {catalog.Name} {catalog.Version}.";
            if (settingsError is not null)
            {
                message += Environment.NewLine + settingsError;
            }

            if (explorerError is not null)
            {
                message += Environment.NewLine + explorerError;
            }

            _workspaceActivity = explorerError is not null ? "Connected · Object Explorer unavailable" :
                settingsError is not null ? "Connected · settings unavailable" : "Connected";
            query.ShowMessage(message, selectMessages: settingsError is not null || explorerError is not null);
        }
    }

    private ConnectionPreferences? GetPreviousConnection(QueryPane? active)
    {
        var previous = active is { ProfileId: { } profileId }
            ? _profiles.FirstOrDefault(profile => profile.ProfileId == profileId &&
                profile.Engine == active.Engine && profile.Endpoint == active.Target) : null;
        previous = active?.DisconnectedConnection ?? previous;
        if (previous is null && _lastConnection is { } last &&
            (active?.Target is null || active.Engine == last.Engine && active.Target == last.Endpoint))
        {
            previous = last;
        }
        return previous;
    }

    private static async Task<(IReadOnlyList<string>? Databases, string? Error)> LoadConnectionDatabasesAsync(
        WorkbayServer server, CancellationToken token)
    {
        try
        {
            return (await server.ListDatabasesAsync(token), null);
        }
        catch (DbException exception) when (!token.IsCancellationRequested)
        {
            return (null, $"Object Explorer could not load databases. {exception.Message}");
        }
    }

    private Task ReconnectQueryAsync(QueryPane query, WorkbayServer server) =>
        RunOperationAsync(query, "Reconnecting query tab…", async token =>
        {
            await OpenSessionAsync(query, server, query.Database, token);
            Report(query, "Query tab reconnected", $"Opened a new {server.Name} session for this tab.");
        });

    private static bool MatchesTarget(QueryPane pane, WorkbayServer server) => pane.Engine == server.Engine &&
        (pane.ProfileId is null || pane.ProfileId == server.Preferences.ProfileId) &&
        (pane.Target is null || pane.Target == server.Preferences.Endpoint);

    private async Task<string?> SaveConnectionAsync(ConnectionRequest request, CancellationToken token)
    {
        var preferences = request.Preferences;
        _lastConnection = preferences;
        try
        {
            if (preferences.ProfileId is { } id)
            {
                var profiles = _profiles.Where(profile => profile.ProfileId != id).Append(preferences)
                    .OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
                await _profilesFile.SaveAsync(profiles, token);
                _profiles = profiles;
                if (preferences.RememberPassword || WindowsCredentials.Read(id) is not null)
                {
                    WindowsCredentials.Save(id, preferences.User, preferences.RememberPassword ? request.Secret : null);
                }
            }
            await _preferencesFile.SaveAsync(preferences, token);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return $"Could not save connection preferences. {exception.Message}";
        }
    }

    private void CanDisconnect(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = CanDisconnectNow;

    private async void DisconnectFromServer(object sender, ExecutedRoutedEventArgs e)
    {
        if (CanDisconnectNow && CurrentServer is { } server)
        {
            await DisconnectFromExplorerAsync(server);
        }
    }

    private async void DisconnectExplorerServer(object sender, RoutedEventArgs e)
    {
        if (GetContextNode(sender)?.Server is { } server)
        {
            await DisconnectFromExplorerAsync(server);
        }
    }

    private async Task DisconnectFromExplorerAsync(WorkbayServer server)
    {
        if (!WorkspaceIdle || Queries.Any(query => query.Server == server && query.Operation is not null))
        {
            return;
        }
        await RunOperationAsync(null, "Disconnecting…", async _ =>
        {
            await DisconnectServerAsync(server);
            _workspaceActivity = "Disconnected";
        }, canCancel: false);
    }

    private void CanNewQuery(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = WorkspaceIdle;

    private void NewQuery(object sender, ExecutedRoutedEventArgs e)
    {
        if (WorkspaceIdle)
        {
            AddQuery("").Editor.Focus();
        }
    }

    private QueryPane AddQuery(string sql, string? database = null, SqlFileReference? file = null, WorkbayServer? server = null) =>
        AddQuery(new QueryDraft(Guid.NewGuid(), ++_queryNumber, sql, file, Engine: server?.Engine ?? ActiveQuery?.Engine ?? DatabaseEngine.MySql),
            database, server: server ?? CurrentServer);

    private QueryPane AddQuery(QueryDraft draft, string? database = null, bool activate = true, WorkbayServer? server = null)
    {
        var query = new QueryPane(draft, database ?? draft.Database ?? (ActiveQuery?.Server == server ? ActiveQuery?.Database : null) ?? server?.Database);
        query.RestoreContext(draft);
        if (server is not null)
        {
            query.AttachServer(server);
        }
        query.Editor.SetWordWrap(_settings.QueryWordWrap);
        query.ExportRequested += ExportResult;
        query.OutputVisibilityChanged += UpdateResultsToggle;
        query.PrepareEditAsync = PrepareResultEditAsync;
        query.ApplyEditsAsync = ApplyResultEditsAsync;
        query.Editor.CompleteMetadataAsync = (context, token) => query.Server?.Completion is { } catalog
            ? catalog.FindAsync(context, query.Database, token)
            : Task.FromResult<IReadOnlyList<SqlCompletionOption>>([]);
        var tab = AddWorkspaceTab(query.DocumentName, query, activate);
        UpdateQueryDocumentCaption(tab, query);
        query.DocumentChanged += () =>
        {
            UpdateQueryDocumentCaption(tab, query);
            QueueDraftCheckpoint();
        };
        QueueDraftCheckpoint();
        return query;
    }

    private WorkspaceTabItem AddWorkspaceTab(string title, FrameworkElement pane, bool activate = true, WorkbayServer? server = null)
    {
        var item = new WorkspaceTabItem
        {
            Server = server,
            Header = title,
            HeaderTemplate = (DataTemplate)Resources["QueryTabHeader"],
            Style = (Style)Resources["WorkspaceTabStyle"],
            IsPinned = pane is QueryPane { IsPinned: true },
            Content = pane,
        };
        if (item.IsPinned)
        {
            _workspaceTabs.Insert(PinnedTabCount, item);
        }
        else
        {
            _workspaceTabs.Add(item);
        }
        if (activate)
        {
            QueryTabs.SelectedItem = item;
        }
        return item;
    }

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T candidate)
            {
                return candidate;
            }
            element = element is Visual ? VisualTreeHelper.GetParent(element) : (element as FrameworkContentElement)?.Parent;
        }
        return null;
    }

    private void CanCloseQuery(object sender, CanExecuteRoutedEventArgs e)
    {
        var item = e.Parameter as TabItem ?? QueryTabs?.SelectedItem as TabItem;
        e.CanExecute = WorkspaceIdle && IsClosableTab(item);
    }

    private async void CloseQuery(object sender, ExecutedRoutedEventArgs e)
    {
        if ((e.Parameter as TabItem ?? QueryTabs.SelectedItem as TabItem) is { } item)
        {
            await CloseTabsAsync([item]);
        }
    }

    private async void CloseTabFromMenu(object sender, RoutedEventArgs e)
    {
        if (ContextTab(sender) is { } tab)
        {
            await CloseTabsAsync([tab]);
        }
    }

    private async void CloseTabsToRightFromMenu(object sender, RoutedEventArgs e)
    {
        if (ContextTab(sender) is { } tab)
        {
            await CloseTabsAsync(TabsToRight(tab));
        }
    }

    private async void CloseAllTabsFromMenu(object sender, RoutedEventArgs e) =>
        await CloseTabsAsync(_workspaceTabs.Where(tab => !IsPinned(tab)).ToArray());

    private static TabItem? ContextTab(object sender) =>
        sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement { Tag: TabItem tab } } } ? tab : null;

    private TabItem[] TabsToRight(TabItem tab)
    {
        int index = QueryTabs.Items.IndexOf(tab);
        return index < 0 ? [] : _workspaceTabs.Skip(index + 1).Where(item => !IsPinned(item)).ToArray();
    }

    private bool CanCloseTabs(TabItem[] items) =>
        WorkspaceIdle && items.Length > 0 && items.All(item => QueryTabs.Items.Contains(item) && IsClosableTab(item));

    private static bool IsClosableTab(TabItem? item) =>
        item is not null && item.Content is not QueryPane { Operation: not null };

    private async Task CloseTabsAsync(TabItem[] items)
    {
        var queries = items.Select(item => item.Content).OfType<QueryPane>().ToArray();
        if (!CanCloseTabs(items) || !ConfirmDiscardEdits(queries))
        {
            return;
        }

        await RunOperationAsync(null, items.Length == 1 ? "Closing tab…" : "Closing tabs…", async token =>
        {
            foreach (var query in queries)
            {
                query.Editor.IsReadOnly = true;
            }
            try
            {
                _workspaceActivity = "Ready";
                if (!await ConfirmCloseQueryDocumentsAsync(queries, token))
                {
                    return;
                }

                await Task.WhenAll(items.Select(ReleaseTabAsync));
                foreach (var item in items)
                {
                    RemoveWorkspaceTab(item);
                }
            }
            finally
            {
                foreach (var query in queries)
                {
                    query.Editor.IsReadOnly = false;
                }
            }
        }, canCancel: false);
    }

    private static async Task ReleaseTabAsync(TabItem item)
    {
        if (item.Content is QueryPane query)
        {
            await ReleaseSessionAsync(query);
            query.ReleaseResultStorage();
        }
        else if (item.Content is ProcessListPane processes)
        {
            await processes.CloseAsync();
        }
        else if (item.Content is QueryProfilerPane profiler)
        {
            await profiler.CloseAsync();
        }
        else if (item.Content is SecurityPane security)
        {
            await security.CloseAsync();
        }
        else if (item.Content is ServerDiagnosticsPane diagnostics)
        {
            await diagnostics.CloseAsync();
        }
        else if (item.Content is ObjectPropertiesPane properties)
        {
            await properties.CloseAsync();
        }
    }

    private void RemoveWorkspaceTab(TabItem item)
    {
        foreach (var server in _servers)
        {
            if (ReferenceEquals(server.ProcessTab, item))
            {
                server.ProcessTab = null;
            }
            if (ReferenceEquals(server.ProfilerTab, item))
            {
                server.ProfilerTab = null;
            }
            if (item.Content is TableDesignerPane designer && server.DesignerTabs.GetValueOrDefault(designer.Table) == item)
            {
                server.DesignerTabs.Remove(designer.Table);
            }
        }
        if (ReferenceEquals(_settingsTab, item))
        {
            _settingsTab = null;
        }
        if (ReferenceEquals(_historyTab, item))
        {
            _historyTab = null;
        }
        _workspaceTabs.Remove(item);
        if (item.Content is QueryPane)
        {
            QueueDraftCheckpoint();
        }
    }

    private void CanToggleResults(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = !_closing && ActiveQuery is not null;

    private void ToggleResults(object sender, ExecutedRoutedEventArgs e) => ActiveQuery?.ToggleOutput();

    private void ChangeResultsPaneVisibility(object sender, RoutedEventArgs e)
    {
        if (!_closing && ActiveQuery is { } query &&
            ToggleResultsButton.IsChecked is { } visible && query.IsOutputVisible != visible)
        {
            query.ToggleOutput();
        }
    }

    private void UpdateResultsToggle()
    {
        bool? outputVisible = ActiveQuery?.IsOutputVisible;
        ToggleResultsButton.IsEnabled = !_closing && outputVisible is not null;
        ToggleResultsButton.IsChecked = outputVisible == true;
        ToggleResultsButton.ToolTip = outputVisible switch
        {
            true => "Hide Results Pane (Ctrl+R)",
            false => "Show Results Pane (Ctrl+R)",
            null => "Toggle Results Pane (Ctrl+R)"
        };
    }

    private void OpenSettings(object sender, RoutedEventArgs e) => ShowSettings();

    private SettingsPane? ShowSettings()
    {
        if (!WorkspaceIdle)
        {
            return null;
        }

        if (_settingsTab is { Content: SettingsPane current } existing)
        {
            QueryTabs.SelectedItem = existing;
            return current;
        }

        var pane = new SettingsPane(_settings);
        pane.SettingsChanged += ApplySettings;
        pane.ShowSaveStatus(_settingsSaveError);
        _settingsTab = AddWorkspaceTab("Settings", pane);
        pane.Categories.Focus();
        return pane;
    }

    private void ApplySettings(WorkbaySettings settings)
    {
        var previous = _settings;
        if (settings == previous)
        {
            return;
        }

        _settings = settings;
        if (previous.Theme != settings.Theme)
        {
            WorkbayThemes.Apply(settings.Theme);
        }
        if (previous.QueryWordWrap != settings.QueryWordWrap)
        {
            ApplyWordWrap();
        }
        if (previous.WrapWorkspaceTabs != settings.WrapWorkspaceTabs)
        {
            WrapWorkspaceTabs = settings.WrapWorkspaceTabs;
            RevealSelectedWorkspaceTab();
        }
        if (previous.ToolbarButtons != settings.ToolbarButtons || previous.ToolbarIconsOnly != settings.ToolbarIconsOnly)
        {
            ApplyToolbarLayout();
        }
        if (_settingsTab?.Content is SettingsPane pane)
        {
            pane.RefreshToolbarAndEditorOptions(settings);
        }
        _pendingSettings = settings;
        if (_settingsWrites.IsCompleted)
        {
            _settingsWrites = SavePendingSettingsAsync();
        }
    }

    private async Task SavePendingSettingsAsync()
    {
        while (_pendingSettings is { } settings)
        {
            _pendingSettings = null;
            try
            {
                await _settingsFile.SaveAsync(settings, CancellationToken.None);
                _settingsSaveError = null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _settingsSaveError = $"Could not save settings. {exception.Message}";
            }
            (_settingsTab?.Content as SettingsPane)?.ShowSaveStatus(_settingsSaveError);
        }
    }

    private void OpenQueryHistory(object sender, RoutedEventArgs e)
    {
        if (!WorkspaceIdle)
        {
            return;
        }

        if (_historyTab is null)
        {
            var pane = new QueryHistoryPane(_history);
            pane.OpenRequested += OpenHistoryEntry;
            _historyTab = AddWorkspaceTab("Query History", pane);
            pane.SearchInput.Focus();
        }
        else
        {
            QueryTabs.SelectedItem = _historyTab;
        }
    }

    private void OpenHistoryEntry(QueryHistoryEntry entry)
    {
        if (WorkspaceIdle)
        {
            var server = _servers.FirstOrDefault(server => server.Engine == entry.Engine && entry.Server == server.Preferences.Endpoint &&
                (entry.ProfileId is null || entry.ProfileId == server.Preferences.ProfileId));
            AddQuery(new QueryDraft(Guid.NewGuid(), ++_queryNumber, entry.Sql, Engine: entry.Engine, ProfileId: entry.ProfileId,
                Target: entry.Server, Database: entry.Database), server: server).Editor.Focus();
        }
    }

    private void RecordHistory(QueryPane query, string sql)
    {
        if (_settings.RecordQueryHistory && query.Server is { } server)
        {
            _history.Record(server.Preferences.Endpoint, query.Session?.CurrentDatabase ?? query.Database, sql,
                server.Engine, server.Preferences.ProfileId, server.Provider.UsesConnectionString ? server.TargetName : null);
        }
    }

    private void QueryTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, QueryTabs))
        {
            if (e.AddedItems.OfType<TabItem>().Concat(e.RemovedItems.OfType<TabItem>()).Any(tab => tab.Content is QueryPane))
            {
                QueueDraftCheckpoint();
            }
            if (ActiveQuery?.Server is { } server)
            {
                _selectedServer = server;
            }
            UpdateWorkspace();
            RevealSelectedWorkspaceTab();
        }
    }

    private async void RefreshExplorer(object sender, RoutedEventArgs e)
    {
        if (((ObjectTree.SelectedItem as ExplorerNode)?.Server ?? CurrentServer ?? _selectedServer) is { } catalog && WorkspaceIdle)
        {
            await RunOperationAsync(null, "Loading databases…", async token =>
            {
                ShowDatabases(catalog, await catalog.ListDatabasesAsync(token));
                _workspaceActivity = "Object Explorer refreshed";
            });
        }
    }

    private void ShowDatabases(WorkbayServer catalog, IReadOnlyList<string> databases, string? emptyText = null)
    {
        CancelExplorerLoads(catalog);
        catalog.ExplorerLifetime = new CancellationTokenSource();
        var server = new ExplorerNode($"{catalog.Name} · {catalog.TargetName}", ExplorerNodeKind.Server)
        {
            IsExpanded = true, Server = catalog
        };
        catalog.Root = server;
        var folder = new ExplorerNode("Databases", ExplorerNodeKind.DatabasesFolder) { IsExpanded = true, Server = catalog };
        server.Children.Add(folder);
        var serverFeatures = new ExplorerNode("Server Features", ExplorerNodeKind.Folder) { Server = catalog };
        AddFeature(DatabaseFeatures.ProcessList, "Process List", ExplorerNodeKind.ProcessList);
        AddFeature(DatabaseFeatures.Profiler, "Query Profiler", ExplorerNodeKind.QueryProfiler);
        AddFeature(DatabaseFeatures.Security, "Users and Permissions", ExplorerNodeKind.Security);
        AddFeature(DatabaseFeatures.Diagnostics, "Server Diagnostics", ExplorerNodeKind.ServerDiagnostics);
        if (serverFeatures.Children.Count > 0)
        {
            server.Children.Add(serverFeatures);
        }
        catalog.DatabaseNodes.Clear();
        SetExplorerDatabases(catalog, folder, databases, emptyText);

        ShowExplorerServers();
        InvalidateCompletionMetadata(catalog);

        UpdateActiveDatabase();

        void AddFeature(DatabaseFeatures feature, string name, ExplorerNodeKind kind)
        {
            if (catalog.Supports(feature))
            {
                serverFeatures.Children.Add(new ExplorerNode(name, kind) { Server = catalog });
            }
        }
    }

    private async void ExpandExplorerNode(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem { DataContext: ExplorerNode { NeedsLoad: true, IsLoading: false } node })
        {
            return;
        }

        if (node.Kind is ExplorerNodeKind.Table or ExplorerNodeKind.View)
        {
            node.SetTableFolders();
            return;
        }

        if (_closing || node.Server is not { ExplorerLifetime: { } lifetime } catalog)
        {
            return;
        }

        await LoadExplorerNodeAsync(catalog, node, lifetime.Token);
    }

    private static async Task LoadExplorerNodeAsync(WorkbayServer catalog, ExplorerNode node, CancellationToken token, bool refresh = false)
    {
        var table = node.Item;
        int version = node.BeginLoad(showPlaceholder: !refresh);
        try
        {
            if (node.Kind == ExplorerNodeKind.Database)
            {
                await LoadDatabaseObjectsAsync(catalog, node, token, version);
            }
            else if (node is
                { Kind: ExplorerNodeKind.Schema or ExplorerNodeKind.TablesFolder or ExplorerNodeKind.ViewsFolder, DatabaseName: { } catalogDatabase })
            {
                var objects = await catalog.ListObjectsAsync(catalogDatabase, token);
                token.ThrowIfCancellationRequested();
                if (node.IsCurrentLoad(version))
                {
                    node.UpdateCatalogObjects(objects);
                }
            }
            else if (node is
            {
                Kind: ExplorerNodeKind.RoutineFolder,
                DatabaseName: { } database,
                Schema: { } schema,
                RoutineKind: { } kind
            })
            {
                var routines = await catalog.ListRoutinesAsync(database, schema, kind, token);
                token.ThrowIfCancellationRequested();
                if (node.IsCurrentLoad(version))
                {
                    node.SetRoutines(routines);
                }
            }
            else if (table is not null && node.TablePart is { } part)
            {
                var members = await catalog.ListTableMembersAsync(table, part, token);
                token.ThrowIfCancellationRequested();
                if (node.IsCurrentLoad(version) && node.Item == table)
                {
                    node.SetTableMembers(members);
                }
            }
        }
        catch (Exception exception) when (!refresh)
        {
            if (!token.IsCancellationRequested && node.IsCurrentLoad(version) && node.Item == table)
            {
                node.ShowLoadError(exception.Message);
            }
        }
        finally
        {
            node.FinishLoad(version);
        }
    }

    private static async Task LoadDatabaseObjectsAsync(WorkbayServer catalog, ExplorerNode node, CancellationToken token,
        int? version = null)
    {
        var contents = await ReadExplorerDatabaseAsync(catalog, node.Name, token);
        if (version is null || node.IsCurrentLoad(version.Value))
        {
            node.SetObjects(contents.Objects, contents.Schemas);
        }
    }

    private static async Task<ExplorerDatabaseContents> ReadExplorerDatabaseAsync(
        WorkbayServer catalog, string database, CancellationToken token)
    {
        var objects = await catalog.ListObjectsAsync(database, token);
        IReadOnlyList<string>? schemas = null;
        if (catalog.Supports(DatabaseFeatures.Schemas))
        {
            schemas = catalog.Provider.UsesConnectionString
                ? objects.Select(item => item.Schema).Where(schema => schema.Length > 0).Distinct(StringComparer.Ordinal).ToArray()
                : await catalog.Connection.ListSchemasAsync(database, token);
        }
        token.ThrowIfCancellationRequested();
        return new ExplorerDatabaseContents(objects, schemas);
    }

    private sealed record ExplorerDatabaseContents(IReadOnlyList<DatabaseObject> Objects, IReadOnlyList<string>? Schemas);

    private static void CancelExplorerLoads(WorkbayServer server)
    {
        var lifetime = server.ExplorerLifetime;
        server.ExplorerLifetime = null;
        lifetime?.Cancel();
        lifetime?.Dispose();
    }

    private async void OnExplorerHeaderDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not FrameworkElement { DataContext: ExplorerNode node } header)
        {
            return;
        }

        if (node.Kind == ExplorerNodeKind.Database)
        {
            e.Handled = true;
            if (node.IsActive)
            {
                if (FindAncestor<TreeViewItem>(header) is { } item)
                {
                    item.SetCurrentValue(TreeViewItem.IsExpandedProperty, !item.IsExpanded);
                }
            }
            else
            {
                await ActivateExplorerDatabaseAsync(node);
            }
        }
        else if (node.Kind == ExplorerNodeKind.ProcessList)
        {
            e.Handled = true;
            OpenProcessList(node.Server);
        }
        else if (node.Kind == ExplorerNodeKind.QueryProfiler)
        {
            e.Handled = true;
            OpenQueryProfiler(node.Server);
        }
        else if (node.Kind == ExplorerNodeKind.Routine)
        {
            e.Handled = true;
            await OpenRoutineDefinitionAsync(node, scriptChanges: false);
        }
        else if (node.Kind == ExplorerNodeKind.Security)
        {
            e.Handled = true;
            OpenSecurity(node.Server);
        }
        else if (node.Kind == ExplorerNodeKind.ServerDiagnostics)
        {
            e.Handled = true;
            OpenServerDiagnostics(node.Server);
        }
    }

    private void OpenProcessListFromMenu(object sender, RoutedEventArgs e) => OpenProcessList(GetContextNode(sender)?.Server);

    private void OpenProcessList(WorkbayServer? server = null)
    {
        if (!WorkspaceIdle || (server ?? CurrentServer ?? _selectedServer) is not { } catalog || !catalog.Supports(DatabaseFeatures.ProcessList))
        {
            return;
        }

        _selectedServer = catalog;
        if (catalog.ProcessTab is { } existing)
        {
            QueryTabs.SelectedItem = existing;
            return;
        }

        catalog.ProcessTab = AddWorkspaceTab("Process List", new ProcessListPane(catalog), server: catalog);
        catalog.ProcessTab.ToolTip = catalog.Preferences.TargetName;
    }

    private void OpenQueryProfilerFromMenu(object sender, RoutedEventArgs e) => OpenQueryProfiler(GetContextNode(sender)?.Server);

    private void OpenQueryProfiler(WorkbayServer? server = null)
    {
        if (!WorkspaceIdle || (server ?? CurrentServer ?? _selectedServer) is not { } catalog || !catalog.Supports(DatabaseFeatures.Profiler))
        {
            return;
        }

        _selectedServer = catalog;
        if (catalog.ProfilerTab is { } existing)
        {
            QueryTabs.SelectedItem = existing;
        }
        else
        {
            var pane = new QueryProfilerPane(catalog);
            pane.OpenRequested += row =>
            {
                if (WorkspaceIdle)
                {
                    AddQuery(row.Statement, row.Database, server: catalog).Editor.Focus();
                }
            };
            catalog.ProfilerTab = AddWorkspaceTab("Query Profiler", pane, server: catalog);
            catalog.ProfilerTab.ToolTip = catalog.Preferences.TargetName;
        }
    }

    private void OnExplorerMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu { PlacementTarget: FrameworkElement { DataContext: ExplorerNode node } } menu)
        {
            bool enabled = WorkspaceIdle && node.Server is not null;
            foreach (var item in menu.Items.OfType<MenuItem>())
            {
                DatabaseFeatures feature = item.Tag switch
                {
                    "CreateDatabase" => DatabaseFeatures.ObjectChanges,
                    "TableDesigner" => DatabaseFeatures.TableDesigner,
                    "ProcessList" => DatabaseFeatures.ProcessList,
                    "Profiler" => DatabaseFeatures.Profiler,
                    "Security" => DatabaseFeatures.Security,
                    "DatabaseSecurity" => DatabaseFeatures.DatabaseSecurity,
                    "Diagnostics" => DatabaseFeatures.Diagnostics,
                    _ => DatabaseFeatures.None
                };
                if (feature != DatabaseFeatures.None)
                {
                    item.Visibility = node.Server?.Supports(feature) == true ? Visibility.Visible : Visibility.Collapsed;
                }
                if (Equals(item.Tag, "Properties"))
                {
                    item.Visibility = node.Server?.Supports(DatabaseFeatures.Properties) == true && ExplorerPropertiesTarget(node) is not null
                        ? Visibility.Visible : Visibility.Collapsed;
                }
                if (Equals(item.Tag, "TablePreview"))
                {
                    item.Header = node.Server?.Provider.Dialect.Preview is not null ? "Select Top _100 Rows" : "Open _SELECT";
                }
                if (Equals(item.Tag, "TableStatistics"))
                {
                    item.Visibility = CanPreviewTableStatistics(node) ? Visibility.Visible : Visibility.Collapsed;
                    if (node.Server is { } server)
                    {
                        item.Header = ObjectPropertiesPane.TableStatisticsMenuHeader(server.Engine);
                    }
                }
                item.IsEnabled = enabled && (item.Tag switch
                {
                    "Activate" => !node.IsActive,
                    "Refresh" => node.Server?.ExplorerLifetime is not null && ExplorerRefreshTarget(node) is { IsLoading: false },
                    _ => true
                });
            }
            UpdateExplorerDdlMenu(sender, e);
            foreach (var separator in menu.Items.OfType<System.Windows.Controls.Separator>())
            {
                var before = menu.Items.Cast<object>().TakeWhile(item => !ReferenceEquals(item, separator));
                var after = menu.Items.Cast<object>().SkipWhile(item => !ReferenceEquals(item, separator)).Skip(1);
                separator.Visibility = before.OfType<MenuItem>().Any(item => item.Visibility == Visibility.Visible) &&
                    after.OfType<MenuItem>().Any(item => item.Visibility == Visibility.Visible)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private void NewExplorerQuery(object sender, RoutedEventArgs e)
    {
        if (WorkspaceIdle && GetContextNode(sender) is
            { Kind: ExplorerNodeKind.Server or ExplorerNodeKind.DatabasesFolder or ExplorerNodeKind.Database, Server: { } server } node)
        {
            AddQuery("", node.Kind == ExplorerNodeKind.Database ? node.Name : null, server: server).Editor.Focus();
        }
    }

    private async void ActivateDatabaseFromMenu(object sender, RoutedEventArgs e)
    {
        if (GetContextNode(sender) is { Kind: ExplorerNodeKind.Database } node)
        {
            await ActivateExplorerDatabaseAsync(node);
        }
    }

    private Task ActivateExplorerDatabaseAsync(ExplorerNode node)
    {
        if (!WorkspaceIdle || node.Server is not { } server)
        {
            return Task.CompletedTask;
        }
        if (ActiveQuery?.Server != server)
        {
            AddQuery("", node.Name, server: server);
        }
        return ActivateDatabaseAsync(node.Name);
    }

    private async void ChooseDatabase(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingDatabaseSelector && sender is ComboBox { SelectedItem: string database })
        {
            await ActivateDatabaseAsync(database);
        }
    }

    private async Task ActivateDatabaseAsync(string database)
    {
        if (!CanEditDatabase || ActiveQuery is not { Server: { } options } query)
        {
            return;
        }

        if (query.Session is { IsConnected: true } && string.Equals(query.Database, database, StringComparison.Ordinal))
        {
            return;
        }

        await RunOperationAsync(query, "Changing active database…", async token =>
        {
            if (query.Session is { } session && !options.Provider.ReconnectToChangeDatabase)
            {
                await session.ChangeDatabaseAsync(database, token);
            }
            else if (query.Session is not null)
            {
                await ReplaceQuerySessionAsync(query, options, database, token);
            }
            else
            {
                await OpenSessionAsync(query, options, database, token);
            }

            query.Activity = "Active database changed";
            QueueDraftCheckpoint();
        }, refreshTransaction: true);
    }

    private void SelectExplorerRow(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { TemplatedParent: TreeViewItem { Focusable: true } item })
        {
            item.Focus();
            item.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
        }
    }

    private void OnExplorerSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        UpdateExplorerActions();

    private void InsertSelect(object sender, RoutedEventArgs e) =>
        InsertSelectFor(ObjectTree.SelectedItem as ExplorerNode);

    private static ExplorerNode? GetContextNode(object sender) =>
        sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement { DataContext: ExplorerNode node } } }
            ? node : null;

    private void InsertSelectFor(ExplorerNode? node)
    {
        if (node is { Kind: ExplorerNodeKind.Table or ExplorerNodeKind.View, Item: { } item, Server: { } server } &&
            ActiveQuery is { } query)
        {
            var target = query.Server == server && (!server.Provider.ReconnectToChangeDatabase || query.Database == item.DatabaseName)
                ? query : AddQuery("", item.DatabaseName, server: server);
            target.InsertSql(server.Preview(item));
        }
    }

    private void SelectTopRowsFromMenu(object sender, RoutedEventArgs e)
    {
        if (WorkspaceIdle && GetContextNode(sender) is { Server: { } server, Item: { } table })
        {
            AddQuery(server.Preview(table), table.DatabaseName, server: server).Editor.Focus();
            if (server.Provider.Dialect.Preview is not null)
            {
                ExecuteQueryCommand.Execute(null, this);
            }
        }
    }

    private async void DesignTableFromMenu(object sender, RoutedEventArgs e)
    {
        if (!WorkspaceIdle || GetContextNode(sender) is not { Server: { } catalog, Item: { } table } ||
            !catalog.Supports(DatabaseFeatures.TableDesigner))
        {
            return;
        }

        if (catalog.DesignerTabs.TryGetValue(table, out var existing))
        {
            QueryTabs.SelectedItem = existing;
            return;
        }

        ITableDesign? design = null;
        await RunOperationAsync(null, "Loading table design…", async token =>
        {
            design = catalog.MySql is { } mysql
                ? new MySqlTableDesignAdapter(await mysql.ReadTableDesignAsync(table, token))
                : await catalog.SqlServer!.ReadTableDesignAsync(table, token);
            _workspaceActivity = "Ready";
        });
        if (design is null || !WorkspaceIdle)
        {
            return;
        }

        var tab = AddTableDesignerTab(catalog, design);
        catalog.DesignerTabs.Add(table, tab);
    }

    private async void CreateTableFromMenu(object sender, RoutedEventArgs e)
    {
        if (!WorkspaceIdle || GetContextNode(sender) is not { Server: { } catalog, DatabaseName: { } database } node ||
            !catalog.Supports(DatabaseFeatures.TableDesigner))
        {
            return;
        }

        ITableDesign? design = null;
        await RunOperationAsync(null, "Opening table designer…", async token =>
        {
            design = catalog.MySql is { } mysql
                ? new MySqlTableDesignAdapter(await mysql.ReadNewTableDesignAsync(database, token))
                : await catalog.SqlServer!.ReadNewTableDesignAsync(database, node.Schema, token);
            _workspaceActivity = "Ready";
        });
        if (design is not null && WorkspaceIdle)
        {
            var tab = AddTableDesignerTab(catalog, design);
            ((TableDesignerPane)tab.Content).TableNameInput.Focus();
        }
    }

    private TabItem AddTableDesignerTab(WorkbayServer server, ITableDesign design)
    {
        var table = design.Table;
        var designer = new TableDesignerPane(design);
        designer.OpenQueryRequested += sql =>
        {
            if (WorkspaceIdle)
            {
                AddQuery(sql, table.DatabaseName, server: server).Editor.Focus();
            }
        };
        string title = design.IsNewTable ? $"Create Table · {table.Schema}" : $"Design · {table.Name}";
        var tab = AddWorkspaceTab(title, designer, server: server);
        tab.ToolTip = $"{server.Preferences.TargetName} · {table.DatabaseName} · {title}";
        return tab;
    }

    private async void ExportResult(QueryPane query, ResultView result)
    {
        if (!WorkspaceIdle || query.Operation is not null)
        {
            return;
        }

        var dialog = new SaveFileDialog { Filter = "CSV files (*.csv)|*.csv", FileName = "query-results.csv", DefaultExt = ".csv" };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var firstPage = result.FirstPage.Select(row => row.Original).ToArray();
        await RunOperationAsync(query, "Exporting CSV…", async token =>
        {
            await Task.Run(() => ResultCsv.ExportAsync(dialog.FileName, result, firstPage, token), token);
            SetActivity(query, "CSV exported");
        });
    }

    private async Task<IResultEdit?> PrepareResultEditAsync(QueryPane query, ResultView result, ResultRow row, int ordinal)
    {
        if (!WorkspaceIdle || query.Server?.Supports(DatabaseFeatures.ResultEditing) != true ||
            query.Operation is not null || query.Session is not { IsConnected: true } session ||
            session != result.Session || result.Origins is not { } origins)
        {
            return null;
        }

        IResultEdit? edit = null;
        await RunOperationAsync(query, "Checking result column…", async token =>
        {
            edit = session is SqlServerSession sqlServer
                ? await sqlServer.PrepareResultEditAsync(origins, row, ordinal, token)
                : await ((MySqlSession)session).PrepareResultEditAsync(origins, row, ordinal, token);
            SetActivity(query, "Ready");
        }, selectMessagesOnError: false, refreshTransaction: true);
        if (edit is null)
        {
            query.ShowResultHint(result, query.Messages.Text);
        }
        return edit;
    }

    private async Task<IReadOnlyDictionary<IResultUpdate, ResultRow?>> ApplyResultEditsAsync(
        QueryPane query, ResultView result, IReadOnlyList<IResultUpdate> updates)
    {
        if (!WorkspaceIdle || query.Server?.Supports(DatabaseFeatures.ResultEditing) != true ||
            query.Operation is not null || query.Session is not { IsConnected: true } session ||
            session != result.Session || result.EditsRequireRefresh)
        {
            Report(query, "Updates unavailable", "The original query session is unavailable for editing.");
            return new Dictionary<IResultUpdate, ResultRow?>();
        }

        var applied = new Dictionary<IResultUpdate, ResultRow?>(updates.Count);
        await RunOperationAsync(query, "Applying updates…", async token =>
        {
            RecordHistory(query, ResultUpdates.Script(updates, query.Engine));
            bool pendingInTransaction = false;
            if (session is SqlServerSession sqlServer)
            {
                try
                {
                    pendingInTransaction = await sqlServer.ApplyResultUpdatesAsync(updates.Cast<SqlServerResultUpdate>().ToArray(),
                        update => applied.Add(update, null), token, (update, row) => applied[update] = row);
                }
                catch (SqlServerEditOutcomeException)
                {
                    result.EditsRequireRefresh = true;
                    throw;
                }
            }
            else
            {
                var byProviderUpdate = updates.Cast<ResultUpdates.MySqlUpdate>().ToDictionary(update => update.Update);
                await ((MySqlSession)session).ApplyResultUpdatesAsync(byProviderUpdate.Keys.ToArray(),
                    update => applied.Add(byProviderUpdate[update], null), token, (update, row) => applied[byProviderUpdate[update]] = row);
            }
            string count = $"{applied.Count:N0} {(applied.Count == 1 ? "row" : "rows")}";
            string transactionNote = pendingInTransaction ? " Changes are pending in the current transaction." : "";
            Report(query, $"{count} updated", $"{count} updated.{transactionNote}");
        }, isQuery: true, selectMessagesOnError: false);
        if (applied.Count > 0 && applied.Count < updates.Count)
        {
            string message = $"{applied.Count:N0} of {updates.Count:N0} row updates completed before processing stopped.";
            Report(query, "Updates partially applied", $"{message}{Environment.NewLine}{query.Messages.Text}", query.SessionLost);
        }
        else if (applied.Values.Any(row => row is null))
        {
            string count = $"{applied.Count:N0} {(applied.Count == 1 ? "row" : "rows")} updated";
            Report(query, count, $"{count}.{Environment.NewLine}{query.Messages.Text}", query.SessionLost);
        }
        return applied;
    }

    private bool ConfirmDiscardEdits(IEnumerable<QueryPane> queries) =>
        !queries.Any(query => query.HasPendingEdits) || _confirmDiscardResultEdits();

    private bool ConfirmDiscardResultEdits() =>
        MessageBox.Show(this, "Discard the pending result edits and continue?", "Pending Result Edits",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void CanExecuteQuery(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = CanExecuteInActiveTab;

    private void CanExplainQuery(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = CanExecuteInActiveTab && ActiveQuery?.Server?.Supports(DatabaseFeatures.ExecutionPlans) == true;

    private async void ExecuteQuery(object sender, ExecutedRoutedEventArgs e) => await ExecuteQueryAsync();

    private async Task ExecuteQueryAsync(bool withActualPlan = false, CurrentStatement? currentStatement = null)
    {
        if (!CanExecuteInActiveTab || ActiveQuery is not { Server: { } options } query ||
            withActualPlan && !options.Supports(DatabaseFeatures.ExecutionPlans))
        {
            return;
        }

        string sql = currentStatement is { } statement
            ? statement.Document[statement.Range.Start..statement.Range.End] : query.SelectedSql;
        if (string.IsNullOrWhiteSpace(sql))
        {
            Report(query, "Editor is empty", "Enter SQL or select the SQL you want to execute.", showMessages: true);
            query.Editor.Focus();
            return;
        }

        var settings = _settings;
        int firstLine = currentStatement is { } location
            ? QueryPane.GetSourceLine(location.Document.AsSpan(0, location.Range.Start)) : query.SelectedSqlFirstLine;
        bool requiresConfirmation;
        try
        {
            if (withActualPlan && options.Engine == DatabaseEngine.MySql)
            {
                _ = MySqlStatements.Analyze(sql, query.Session?.ServerVersion ?? options.Version);
            }
            requiresConfirmation = settings.ConfirmUnsafeUpdates &&
                await options.Connection.RequiresConfirmationAsync(sql, options.Version, firstLine);
        }
        catch (InvalidOperationException exception)
        {
            Report(query, "Script could not be submitted", exception.Message, showMessages: true);
            return;
        }
        if (!CanExecuteInActiveTab || ActiveQuery != query || query.Server != options || !IsSqlCurrent())
        {
            return;
        }
        if (requiresConfirmation && !_confirmUnsafeSql())
        {
            SetActivity(query, "Execution cancelled");
            return;
        }
        if (!ConfirmDiscardEdits([query]))
        {
            return;
        }

        query.ClearOutput(withActualPlan ? "Waiting for the actual plan…" : "Waiting for result sets…");
        query.Editor.ResetCompletion();
        query.RevealOutput();
        if (currentStatement is { } run)
        {
            query.Editor.ShowExecutedStatement(run.Range);
        }
        string running = currentStatement is not null ? $"Executing statement at line {firstLine:N0}…" :
            withActualPlan ? "Executing with actual plan…" : "Executing…";
        await RunOperationAsync(query, running, async token =>
        {
            if (query.Session is null)
            {
                await OpenSessionAsync(query, options, query.Database, token);
            }

            var session = query.Session!;
            var timer = Stopwatch.StartNew();
            token.ThrowIfCancellationRequested();
            if (withActualPlan && session is MySqlSession mysql)
            {
                RecordHistory(query, MySqlStatements.Analyze(sql, mysql.ServerVersion));
                var actual = await Task.Run(() => mysql.CaptureActualPlanAsync(sql, token, settings.DefaultSelectLimit), token);
                ShowCapturedPlan(query, actual);
                Report(query, "Actual execution plan ready", $"MySQL returned its measured plan in {timer.Elapsed.TotalSeconds:F2} s.");
                return;
            }

            RecordHistory(query, sql);
            // Buffered reads and value conversion can complete synchronously in the connector.
            var publish = query.CreateResultPublisher();
            QuerySummary summary;
            ExecutionPlan? plan = null;
            string? planNotice = null;
            bool changesSchema = false;
            try
            {
                summary = await Task.Run(async () =>
                {
                    changesSchema = options.Provider.Dialect.MayChangeSchema(sql);
                    if (withActualPlan && session is SqlServerSession sqlServer)
                    {
                        var captured = await sqlServer.ExecuteWithActualPlanAsync(sql, publish, token, settings.DefaultSelectLimit, firstLine);
                        (var result, plan, planNotice) = captured;
                        return result;
                    }
                    return await options.Connection.ExecuteAsync(session, sql, publish, token, settings.DefaultSelectLimit, firstLine);
                }, token);
            }
            finally
            {
                if (changesSchema)
                {
                    InvalidateCompletionMetadata(options);
                }
            }

            string message = $"Completed in {timer.Elapsed.TotalSeconds:F2} s. " +
                $"Read {summary.RowsRead:N0} rows across {summary.ResultSetCount:N0} result sets.";
            if (currentStatement is not null)
            {
                message = $"Statement at line {firstLine:N0}. {message}";
            }
            if (summary.RowsAffected is long affected)
            {
                message += $" Rows affected: {affected:N0}.";
            }

            if (summary.PreviewLimited)
            {
                message += " The grid shortened some columns or large cell values.";
            }
            if (summary.RowsRetained is { } retained)
            {
                message += $" Preview and CSV retained {retained:N0} of {summary.RowsRead:N0} rows.";
            }

            if (token.IsCancellationRequested)
            {
                message += " The server reported completion after cancellation was requested.";
            }

            if (planNotice is not null)
            {
                message += $" {planNotice}";
            }
            if (plan is not null)
            {
                ShowCapturedPlan(query, plan);
            }

            string activity = summary.PreviewLimited || summary.RowsRetained is not null ? "Completed · preview limited" :
                plan is not null ? "Actual execution plan ready" : withActualPlan ? "Completed · no actual plan" : "Completed";
            Report(query, activity, AppendQueryMessages(query, message), !query.HasResults && plan is null);
        }, isQuery: true);

        bool IsSqlCurrent() => currentStatement is { } captured ? captured.IsCurrent(query.Editor) :
            query.SelectedSql == sql && query.SelectedSqlFirstLine == firstLine;
    }

    private async void ExplainQuery(object sender, ExecutedRoutedEventArgs e)
    {
        if (!CanExecuteInActiveTab || ActiveQuery is not { Server: { } options } query ||
            !options.Supports(DatabaseFeatures.ExecutionPlans))
        {
            return;
        }

        string sql = query.SelectedSql;
        if (string.IsNullOrWhiteSpace(sql))
        {
            SetActivity(query, "Enter SQL to explain");
            query.Editor.Focus();
            return;
        }
        if (!ConfirmDiscardEdits([query]))
        {
            return;
        }

        int rowLimit = _settings.DefaultSelectLimit;
        query.ClearOutput($"Waiting for {options.Name}'s estimated plan…");
        query.Editor.ResetCompletion();
        query.RevealOutput();
        await RunOperationAsync(query, "Explaining…", async token =>
        {
            if (query.Session is null)
            {
                await OpenSessionAsync(query, options, query.Database, token);
            }

            var plan = await Task.Run(async () =>
            {
                if (query.Session is SqlServerSession sqlServer)
                {
                    return await sqlServer.ExplainAsync(sql, token);
                }

                var mysql = await ((MySqlSession)query.Session!).ExplainAsync(sql, token, rowLimit);
                return mysql.ToExecutionPlan();
            }, token);
            RecordHistory(query, options.Engine == DatabaseEngine.MySql ? MySqlStatements.Explain(sql) : sql);
            ShowCapturedPlan(query, plan);
            Report(query, "Execution plan ready", $"{options.Name} returned its estimated execution plan.");
        }, isQuery: true);
    }

    private bool ConfirmUnsafeSql() =>
        MessageBox.Show(this, "This SQL may change or delete every row in a table, or drop database objects. Run it?",
            "SAFE UPDATES", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private static async Task OpenSessionAsync(
        QueryPane query, WorkbayServer options, string? database, CancellationToken token)
    {
        var session = await options.ConnectAsync(database, token);
        SetQuerySession(query, session);
    }

    private static void SetQuerySession(QueryPane query, IDatabaseSession session)
    {
        query.Database = NormalizeDatabase(session.CurrentDatabase);
        query.SessionLost = false;
        query.Session = session;
    }

    private static string? NormalizeDatabase(string? database) => string.IsNullOrEmpty(database) ? null : database;

    private void CanCancelOperation(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = !_closing && ActiveOperation?.CanCancel == true;

    private void CancelOperation(object sender, ExecutedRoutedEventArgs e)
    {
        if (!_closing && ActiveOperation is { CanCancel: true } operation)
        {
            operation.Cancel();
            SetActivity(ActiveQuery?.Operation == operation ? ActiveQuery : null, "Cancellation requested…");
        }
    }

    private async Task RunOperationAsync(
        QueryPane? query, string activity, Func<CancellationToken, Task> work, bool isQuery = false, bool canCancel = true,
        bool selectMessagesOnError = true, bool refreshTransaction = false)
    {
        if (!WorkspaceIdle || query?.Operation is not null)
        {
            return;
        }

        QueryPane? messageTarget = query ?? ActiveQuery;
        var operation = new RunningOperation(canCancel, isQuery);
        if (query is null)
        {
            _workspaceOperation = operation;
        }
        else
        {
            query.Operation = operation;
        }

        SetActivity(query, activity);
        UpdateWorkspace();
        try
        {
            await work(operation.Token);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
            ReportOperationError(query, messageTarget, "Cancelled",
                isQuery ? "Query cancelled. Results from the batch may be partial." : "Operation cancelled.", isQuery, selectMessagesOnError);
        }
        catch (Exception exception)
        {
            string error = exception is MySqlException { SqlState: not null } mysql
                ? $"MySQL {mysql.Number} ({mysql.SqlState}): {mysql.Message}"
                : exception.Message;
            string label = exception is MySqlException { ErrorCode: MySqlErrorCode.CommandTimeoutExpired } or
                SqlServerQueryException { IsTimeout: true } or SqlException { Number: -2 }
                ? "Operation timed out" : "Operation failed";
            ReportOperationError(query, messageTarget, label, error, isQuery, selectMessagesOnError);
        }
        finally
        {
            try
            {
                await operation.FinishCancellationAsync();
            }
            catch (AggregateException)
            {
                messageTarget?.Messages.AppendText(Environment.NewLine + "A cancellation callback failed.");
            }

            if (query is null)
            {
                _workspaceOperation = null;
                if (messageTarget is { Operation: null })
                {
                    messageTarget.Activity = _workspaceActivity;
                }
            }
            else
            {
                if (!_closing && (isQuery || refreshTransaction))
                {
                    await RefreshTransactionAsync(query);
                }
                if (query.Session is { IsConnected: false })
                {
                    query.SessionLost = true;
                    await ReleaseSessionAsync(query);
                }
                else if (query.Session is { } session)
                {
                    string? database = NormalizeDatabase(session.CurrentDatabase);
                    if (database != query.Database)
                    {
                        query.Database = database;
                        QueueDraftCheckpoint();
                    }
                }

                query.Operation = null;
                if (isQuery)
                {
                    query.FinishQuery();
                }
            }

            operation.Complete();
            UpdateWorkspace();
        }
    }

    private void ReportOperationError(
        QueryPane? query, QueryPane? messageTarget, string label, string error, bool isQuery, bool selectMessages)
    {
        if (query?.Session is { IsConnected: false })
        {
            selectMessages = true;
            label = "Query tab disconnected";
            string outcome = isQuery ? $" The server outcome is unknown.{Environment.NewLine}" : Environment.NewLine;
            error = $"The {query.Server?.Name ?? "database"} session was lost. Use Connect to open a new session for this tab.{outcome}{error}";
        }

        SetActivity(query, label);
        if (messageTarget is not null && (query is not null || messageTarget.Operation is null))
        {
            messageTarget.ShowMessage(isQuery ? AppendQueryMessages(messageTarget, error) : error, selectMessages);
        }
    }

    private static string AppendQueryMessages(QueryPane query, string outcome) =>
        string.IsNullOrWhiteSpace(query.Messages.Text) ? outcome : query.Messages.Text.TrimEnd() + Environment.NewLine + outcome;

    private void Report(QueryPane query, string activity, string message, bool showMessages = false)
    {
        SetActivity(query, activity);
        query.ShowMessage(message, showMessages);
    }

    private void SetActivity(QueryPane? query, string text)
    {
        if (query is null)
        {
            _workspaceActivity = text;
        }
        else
        {
            query.Activity = text;
        }

        UpdateActivity();
    }

    private void UpdateActivity()
    {
        var query = ActiveQuery;
        ActivityStatus.Text = _closing ? "Closing…" :
            query?.Operation is null && _workspaceOperation is not null ? _workspaceActivity :
            query?.Operation is not null ? query.Activity : _draftSaveError ?? query?.Activity ?? _workspaceActivity;
        ActivityProgress.Visibility = ActiveOperation is null ? Visibility.Collapsed : Visibility.Visible;
        SettingsMenuItem.IsEnabled = WorkspaceIdle;
        QueryProfilerMenuItem.IsEnabled = WorkspaceIdle && (CurrentServer ?? _selectedServer)?.Supports(DatabaseFeatures.Profiler) == true;
        WordWrapButton.IsEnabled = WordWrapMenuItem.IsEnabled = !_closing;
        UpdateExecutionElapsed();
        CommandManager.InvalidateRequerySuggested();
    }

    private void UpdateExecutionElapsed()
    {
        if (ActiveQuery?.Operation is { IsQuery: true } operation)
        {
            var elapsed = operation.Elapsed;
            ExecutionElapsed.Text = $"{(long)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
            ExecutionElapsed.Visibility = Visibility.Visible;
            if (!_executionClock.IsEnabled)
            {
                _executionClock.Start();
            }
        }
        else
        {
            ExecutionElapsed.Visibility = Visibility.Collapsed;
            _executionClock.Stop();
        }
    }

    private void UpdateWorkspace()
    {
        var query = ActiveQuery;
        foreach (TabItem item in QueryTabs.Items)
        {
            item.Tag = item.Content is QueryPane { Operation: not null };
        }

        var currentServer = CurrentServer;
        DatabaseEngine? engine = currentServer?.Engine ?? (query?.Target is not null ? query.Engine : null);
        ConnectionEngineIcon.Tag = engine;
        ConnectionEngineIcon.Visibility = engine is not null ? Visibility.Visible : Visibility.Collapsed;
        if (currentServer is { } server)
        {
            string context = (QueryTabs.SelectedItem as TabItem)?.Content switch
            {
                ProcessListPane => "Process List",
                QueryProfilerPane => "Query Profiler",
                QueryPane { SessionLost: true } => "Query tab disconnected",
                _ => query?.Database ?? "No active database"
            };
            ConnectionStatus.Text = $"{server.ConnectionLabel}   ·   {server.Name} {server.Version}   ·   {context}";
        }
        else
        {
            ConnectionStatus.Text = query?.TargetLabel is { } target ? $"Disconnected · {query.EngineName} · {target}" : "Disconnected";
        }

        UpdateExplorerActions();
        UpdateActiveServer();
        UpdateActiveDatabase();
        if (query is not null)
        {
            UpdateTransactionPanel(query);
        }
        UpdateResultsToggle();
        UpdateActivity();
    }

    private void UpdateExplorerActions()
    {
        RefreshButton.IsEnabled = WorkspaceIdle && _servers.Count > 0;
        ObjectTree.IsEnabled = _servers.Count > 0 && !_closing;
        UpdateExplorerSearch();
        InsertSelectButton.IsEnabled = !_closing && ExplorerSearchPanel.Visibility != Visibility.Visible && ActiveQuery is not null &&
            ObjectTree.SelectedItem is ExplorerNode { Kind: ExplorerNodeKind.Table or ExplorerNodeKind.View };
    }

    private void UpdateActiveDatabase()
    {
        string? database = ActiveQuery?.Database;
        var node = database is null ? null : ActiveQuery?.Server?.DatabaseNodes.GetValueOrDefault(database);
        if (!ReferenceEquals(node, _activeDatabaseNode))
        {
            _activeDatabaseNode?.IsActive = false;
            _activeDatabaseNode = node;
            node?.IsActive = true;
        }

        ActiveDatabaseBox.IsEnabled = CanEditDatabase;
        var choices = CurrentServer?.DatabaseNodes.Keys.ToArray() ?? [];
        bool sameChoices = ActiveDatabaseBox.ItemsSource is IEnumerable<string> current && current.SequenceEqual(choices, StringComparer.Ordinal);
        if (sameChoices && Equals(ActiveDatabaseBox.SelectedItem, database))
        {
            return;
        }
        _updatingDatabaseSelector = true;
        try
        {
            if (!sameChoices)
            {
                ActiveDatabaseBox.ItemsSource = choices;
            }
            ActiveDatabaseBox.SelectedItem = database;
        }
        finally
        {
            _updatingDatabaseSelector = false;
        }
    }

    private static async Task ReleaseSessionAsync(QueryPane query)
    {
        query.CommitActiveEdit();
        var session = query.Session;
        query.Session = null;
        if (session is not null)
        {
            try
            {
                await session.DisposeAsync();
            }
            catch (Exception exception)
            {
                query.Messages.AppendText(Environment.NewLine + $"Error while releasing the connection: {exception.Message}");
            }
        }
    }

    private async Task DisconnectServerAsync(WorkbayServer server)
    {
        CancelExplorerLoads(server);
        var toolTabs = _workspaceTabs.OfType<WorkspaceTabItem>().Where(tab => tab.Server == server).ToArray();
        foreach (var tab in toolTabs)
        {
            await ReleaseTabAsync(tab);
            RemoveWorkspaceTab(tab);
        }
        foreach (var query in Queries.Where(query => query.Server == server).ToArray())
        {
            await ReleaseSessionAsync(query);
            query.SessionLost = false;
            query.Activity = "Disconnected";
            query.DetachServer();
        }
        _servers.Remove(server);
        QueueDraftCheckpoint();
        if (_selectedServer == server)
        {
            _selectedServer = _servers.LastOrDefault();
        }
        ShowExplorerServers();
    }

    private async Task DisconnectWorkspaceAsync()
    {
        foreach (var server in _servers.ToArray())
        {
            await DisconnectServerAsync(server);
        }
    }

    private void ShowExplorerServers()
    {
        ObjectTree.ItemsSource = _servers.Select(server => server.Root).OfType<ExplorerNode>().ToArray();
        ExplorerHint.Visibility = _servers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InvalidateCompletionMetadata(WorkbayServer server)
    {
        server.Completion = new SqlCompletionCatalog(server, server.DatabaseNodes.Keys.ToArray());
        foreach (var query in Queries.Where(query => query.Server == server))
        {
            query.Editor.ResetCompletion();
        }
        UpdateExplorerSearch();
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        e.Cancel = true;
        if (_closing || !ConfirmDiscardEdits(Queries))
        {
            return;
        }

        if (_draftRevision == _savedDraftRevision && _draftWrites.IsCompleted && _servers.Count == 0 &&
            _workspaceOperation is null && _history.PendingWrites.IsCompleted && _settingsWrites.IsCompleted &&
            Queries.All(query => query.Session is null && query.Operation is null))
        {
            e.Cancel = false;
            return;
        }

        _closing = true;
        QueryTabs.IsEnabled = false;
        _draftDebounce.Stop();
        var operations = Queries.Select(query => query.Operation).Append(_workspaceOperation).OfType<RunningOperation>().ToArray();
        foreach (var operation in operations)
        {
            operation.Cancel();
        }

        UpdateWorkspace();
        await Dispatcher.Yield(DispatcherPriority.Background);
        await Task.WhenAll(operations.Select(operation => operation.Completion));
        await SaveQueryDraftsAsync();
        if (_draftSaveError is { } error &&
            MessageBox.Show(this, $"{error}{Environment.NewLine}{Environment.NewLine}Close without saving the latest query drafts?",
                "Query drafts", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            _closing = false;
            QueryTabs.IsEnabled = true;
            UpdateWorkspace();
            return;
        }

        _trackDrafts = false;
        await Task.WhenAll(_history.PendingWrites, _settingsWrites);
        await DisconnectWorkspaceAsync();
        _allowClose = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        foreach (var server in _servers)
        {
            CancelExplorerLoads(server);
        }
        _executionClock.Stop();
        _draftDebounce.Stop();
        _draftStore.Dispose();
        foreach (var query in Queries)
        {
            query.ReleaseResultStorage();
        }
        base.OnClosed(e);
    }
}
