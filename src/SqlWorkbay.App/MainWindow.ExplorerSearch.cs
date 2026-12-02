using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private const int ExplorerSearchLimit = 200;
    private readonly Dictionary<ExplorerSearchSource, ExplorerDatabaseContents> _explorerCatalogs = [];
    private readonly Dictionary<ExplorerSearchSource, ExplorerSearchDetails> _explorerDetails = [];
    private ExplorerSearchSource[] _explorerSearchSources = [];
    private CancellationTokenSource? _explorerSearchRequest;
    private string? _explorerSearchFilter;

    private void ExplorerSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (ExplorerSearchPanel is not null)
        {
            UpdateExplorerActions();
        }
    }

    private void UpdateExplorerSearch()
    {
        string text = ExplorerSearchInput.Text.Trim();
        bool showSearch = !_closing && ObjectTree.IsEnabled && text.Length > 0;
        ExplorerSearchPanel.Visibility = showSearch ? Visibility.Visible : Visibility.Collapsed;
        ObjectTree.Visibility = showSearch ? Visibility.Hidden : Visibility.Visible;

        if (!showSearch && _explorerSearchFilter is null && _explorerCatalogs.Count == 0)
        {
            return;
        }
        var sources = _servers.Where(server => server.ExplorerLifetime is not null)
            .SelectMany(server => server.DatabaseNodes.Values.Select(database =>
                new ExplorerSearchSource(server, database, server.ExplorerLifetime!.Token, server.Completion))).ToArray();
        bool sourcesChanged = !_explorerSearchSources.SequenceEqual(sources);
        if (sourcesChanged)
        {
            var current = sources.ToHashSet();
            foreach (var source in _explorerCatalogs.Keys.Where(source => !current.Contains(source)).ToArray())
            {
                _explorerCatalogs.Remove(source);
                _explorerDetails.Remove(source);
            }
            _explorerSearchSources = sources;
        }
        if (!sourcesChanged && _explorerSearchFilter == (showSearch ? text : null))
        {
            return;
        }

        _explorerSearchRequest?.Cancel();
        _explorerSearchRequest = null;
        _explorerSearchFilter = showSearch ? text : null;
        ExplorerSearchResults.ItemsSource = null;
        if (showSearch)
        {
            ExplorerSearchScopeLabel.Text = "All connected databases";
            _ = SearchExplorerAsync(sources, text);
        }
    }

    private async Task SearchExplorerAsync(ExplorerSearchSource[] sources, string text)
    {
        using var request = new CancellationTokenSource();
        var token = request.Token;
        _explorerSearchRequest = request;
        var hits = new List<ExplorerSearchHit>();
        bool incomplete = false;
        try
        {
            foreach (var source in sources)
            {
                Add(new ExplorerSearchHit(source, source.Database.Name, source.Database.Name, ExplorerNodeKind.Database));
            }
            ShowExplorerSearchResults(hits, searching: true, incomplete);
            await Task.Delay(180, token);

            var catalogs = new List<(ExplorerSearchSource Source, ExplorerDatabaseContents Contents)>();
            foreach (var group in sources.Chunk(4))
            {
                var loaded = await Task.WhenAll(group.Select(source => ReadSearchCatalogAsync(source, token)));
                token.ThrowIfCancellationRequested();
                foreach (var (source, contents) in loaded)
                {
                    if (contents is null)
                    {
                        incomplete = true;
                        continue;
                    }
                    catalogs.Add((source, contents));
                    foreach (string schema in contents.Schemas ?? [])
                    {
                        if (schema.Length > 0)
                        {
                            Add(new ExplorerSearchHit(source, schema, schema, ExplorerNodeKind.Schema));
                        }
                    }
                    foreach (var item in contents.Objects)
                    {
                        Add(new ExplorerSearchHit(source, item.Name, ObjectLabel(source, item),
                            item.Kind == DatabaseObjectKind.View ? ExplorerNodeKind.View : ExplorerNodeKind.Table, item));
                    }
                }
                ShowExplorerSearchResults(hits, searching: true, incomplete);
            }

            foreach (var (source, contents) in catalogs)
            {
                if (hits.Count > ExplorerSearchLimit)
                {
                    break;
                }
                if (!_explorerDetails.TryGetValue(source, out var details))
                {
                    using var load = CancellationTokenSource.CreateLinkedTokenSource(source.Lifetime, token);
                    try
                    {
                        details = await ReadExplorerSearchDetailsAsync(source, contents, load.Token);
                    }
                    catch (OperationCanceledException) when (source.Lifetime.IsCancellationRequested)
                    {
                        continue;
                    }
                    token.ThrowIfCancellationRequested();
                    _explorerDetails[source] = details;
                }
                incomplete |= details.Incomplete;
                foreach (var hit in details.Hits)
                {
                    Add(hit);
                }
                ShowExplorerSearchResults(hits, searching: true, incomplete);
            }

            token.ThrowIfCancellationRequested();
            ShowExplorerSearchResults(hits, searching: false, incomplete);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_explorerSearchRequest, request))
            {
                _explorerSearchRequest = null;
            }
        }

        void Add(ExplorerSearchHit hit)
        {
            if (hits.Count <= ExplorerSearchLimit && (hit.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                text.Contains('.') && $"{hit.Source.Database.Name}.{hit.Label}".Contains(text, StringComparison.OrdinalIgnoreCase)))
            {
                hits.Add(hit);
            }
        }
    }

    private async Task<(ExplorerSearchSource Source, ExplorerDatabaseContents? Contents)> ReadSearchCatalogAsync(
        ExplorerSearchSource source, CancellationToken token)
    {
        if (_explorerCatalogs.TryGetValue(source, out var cached))
        {
            return (source, cached);
        }
        using var load = CancellationTokenSource.CreateLinkedTokenSource(source.Lifetime, token);
        try
        {
            var contents = await ReadExplorerDatabaseAsync(source.Server, source.Database.Name, load.Token);
            load.Token.ThrowIfCancellationRequested();
            _explorerCatalogs[source] = contents;
            return (source, contents);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return (source, null);
        }
    }

    private static async Task<ExplorerSearchDetails> ReadExplorerSearchDetailsAsync(ExplorerSearchSource source,
        ExplorerDatabaseContents contents, CancellationToken token)
    {
        var hits = new List<ExplorerSearchHit>();
        bool incomplete = false;
        IReadOnlyList<CatalogMemberPath>? members = null;
        try
        {
            members = await source.Server.Connection.ListMemberPathsAsync(source.Database.Name, token);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // Some connections only allow the per-object metadata requests.
        }
        if (members is not null)
        {
            hits.AddRange(members.Select(path => MemberHit(path.Item, path.Part, path.Name)));
        }
        else
        {
            foreach (var group in contents.Objects.Chunk(4))
            {
                var results = await Task.WhenAll(group.Select(ReadMembersAsync));
                foreach (var result in results)
                {
                    hits.AddRange(result.Hits);
                    incomplete |= result.Incomplete;
                }
            }
        }

        if (source.Server.Supports(DatabaseFeatures.Routines))
        {
            foreach (string schema in contents.Schemas ?? [source.Database.Name])
            {
                foreach (var kind in new[] { DatabaseObjectKind.Procedure, DatabaseObjectKind.Function })
                {
                    try
                    {
                        var routines = await source.Server.ListRoutinesAsync(source.Database.Name, schema, kind, token);
                        hits.AddRange(routines.Select(item => new ExplorerSearchHit(source, item.Name, ObjectLabel(source, item),
                            ExplorerNodeKind.Routine, item)));
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        incomplete = true;
                    }
                }
            }
        }
        token.ThrowIfCancellationRequested();
        return new ExplorerSearchDetails(hits.Distinct().ToArray(), incomplete);

        ExplorerSearchHit MemberHit(DatabaseObject item, CatalogPart part, string name) =>
            new(source, name, $"{ObjectLabel(source, item)}.{name}", ExplorerNodeKind.TableMember, item, part);

        async Task<ExplorerSearchDetails> ReadMembersAsync(DatabaseObject item)
        {
            var matches = new List<ExplorerSearchHit>();
            bool failed = false;
            foreach (var part in source.Server.TableParts(item.Kind))
            {
                try
                {
                    var entries = await source.Server.ListTableMembersAsync(item, part, token);
                    matches.AddRange(entries.Select(member => MemberHit(item, part, member.Name)));
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    failed = true;
                }
            }
            return new ExplorerSearchDetails(matches, failed);
        }
    }

    private static string ObjectLabel(ExplorerSearchSource source, DatabaseObject item) =>
        source.Server.Supports(DatabaseFeatures.Schemas) && item.Schema.Length > 0 ? $"{item.Schema}.{item.Name}" : item.Name;

    private void ShowExplorerSearchResults(List<ExplorerSearchHit> hits, bool searching, bool incomplete)
    {
        var previous = ExplorerSearchResults.SelectedItem as ExplorerSearchHit;
        if (ExplorerSearchResults.Items.Count != Math.Min(hits.Count, ExplorerSearchLimit))
        {
            var visible = hits.Take(ExplorerSearchLimit).ToArray();
            ExplorerSearchResults.ItemsSource = visible;
            ExplorerSearchResults.SelectedItem = visible.FirstOrDefault(hit => hit == previous) ?? visible.FirstOrDefault();
        }
        ExplorerSearchStatus.Text = (hits.Count, searching) switch
        {
            (> ExplorerSearchLimit, _) => $"First {ExplorerSearchLimit:N0} matches. Refine the search to narrow the results.",
            (0, true) => "Searching…",
            (_, true) => $"Searching… {hits.Count:N0} found",
            (0, false) => "No matching objects.",
            (1, false) => "1 match",
            _ => $"{hits.Count:N0} matches"
        };
        if (incomplete && !searching)
        {
            ExplorerSearchStatus.Text += Environment.NewLine + "Some metadata could not be searched.";
        }
    }

    private void ClearExplorerSearch(object sender, RoutedEventArgs e)
    {
        ExplorerSearchInput.Clear();
        ExplorerSearchInput.Focus();
    }

    private async void ExplorerSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ExplorerSearchInput.Text.Length > 0)
        {
            ClearExplorerSearch(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && ExplorerSearchResults.SelectedItem is ExplorerSearchHit hit)
        {
            e.Handled = true;
            await RevealExplorerSearchHitAsync(hit);
        }
        else if (e.Key == Key.Down && ReferenceEquals(sender, ExplorerSearchInput) &&
            ExplorerSearchResults.SelectedItem is ExplorerSearchHit first)
        {
            ExplorerSearchResults.ScrollIntoView(first);
            ExplorerSearchResults.UpdateLayout();
            (ExplorerSearchResults.ItemContainerGenerator.ContainerFromItem(first) as ListBoxItem)?.Focus();
            e.Handled = true;
        }
    }

    private async void RevealExplorerSearchResult(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left &&
            FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is ExplorerSearchHit hit)
        {
            e.Handled = true;
            await RevealExplorerSearchHitAsync(hit);
        }
    }

    private async Task RevealExplorerSearchHitAsync(ExplorerSearchHit hit)
    {
        var source = hit.Source;
        if (!_explorerSearchSources.Contains(source) || source.Server.Root is not { } root ||
            root.Children.FirstOrDefault(node => node.Kind == ExplorerNodeKind.DatabasesFolder) is not { } databases ||
            !databases.Children.Contains(source.Database))
        {
            return;
        }
        string? text = _explorerSearchFilter;
        var path = new List<ExplorerNode> { root, databases, source.Database };
        try
        {
            if (hit.Kind != ExplorerNodeKind.Database && !await AppendExplorerObjectPathAsync(path, hit))
            {
                if (_explorerSearchFilter == text)
                {
                    ExplorerSearchStatus.Text = "This object could not be opened. Refresh Object Explorer and try again.";
                }
                return;
            }
        }
        catch (OperationCanceledException) when (source.Lifetime.IsCancellationRequested)
        {
            return;
        }
        if (_explorerSearchFilter == text && _explorerSearchSources.Contains(source))
        {
            ExplorerSearchInput.Clear();
            RevealExplorerPath(path);
        }
    }

    private async Task<bool> AppendExplorerObjectPathAsync(List<ExplorerNode> path, ExplorerSearchHit hit)
    {
        var source = hit.Source;
        var database = source.Database;
        var token = source.Lifetime;
        string schemaName = hit.Item?.Schema ?? hit.Name;
        var schema = FindSchema();
        _explorerCatalogs.TryGetValue(source, out var contents);
        if (contents is not null && (database.NeedsLoad || (schema is null && contents.Schemas is not null &&
            (contents.Schemas.Contains(schemaName, StringComparer.Ordinal) || (schemaName.Length > 0 &&
                contents.Objects.Any(item => item.Schema == schemaName))))))
        {
            int version = database.BeginLoad(showPlaceholder: false);
            database.SetObjects(contents.Objects, contents.Schemas);
            database.FinishLoad(version);
            schema = FindSchema();
        }

        if (schema is not null)
        {
            path.Add(schema);
        }
        if (hit.Item is not { } item)
        {
            return schema is not null;
        }
        var parent = schema ?? database;
        var folder = parent.Children.FirstOrDefault(node => item.Kind switch
        {
            DatabaseObjectKind.Table => node.Kind == ExplorerNodeKind.TablesFolder,
            DatabaseObjectKind.View => node.Kind == ExplorerNodeKind.ViewsFolder,
            _ => node.RoutineKind == item.Kind
        });
        if (folder is null)
        {
            return false;
        }
        path.Add(folder);
        var target = folder.Children.FirstOrDefault(node => node.Item == item);
        if (target is null)
        {
            if (folder.Kind == ExplorerNodeKind.RoutineFolder)
            {
                await LoadExplorerNodeAsync(source.Server, folder, token);
            }
            else if (contents is not null)
            {
                folder.UpdateCatalogObjects(contents.Objects);
            }
            target = folder.Children.FirstOrDefault(node => node.Item == item);
        }
        if (target is null)
        {
            return false;
        }
        path.Add(target);
        if (hit.Part is not { } part)
        {
            return true;
        }
        if (target.NeedsLoad)
        {
            target.SetTableFolders();
        }
        if (target.Children.FirstOrDefault(node => node.TablePart == part) is not { } partFolder)
        {
            return false;
        }
        var member = partFolder.Children.FirstOrDefault(node => node.Member?.Name == hit.Name);
        if (member is null)
        {
            await LoadExplorerNodeAsync(source.Server, partFolder, token);
            member = partFolder.Children.FirstOrDefault(node => node.Member?.Name == hit.Name);
        }
        if (member is null)
        {
            return false;
        }
        path.Add(partFolder);
        path.Add(member);
        return true;

        ExplorerNode? FindSchema() => database.Children.FirstOrDefault(node => node.Kind == ExplorerNodeKind.Schema &&
            node.Schema == schemaName);
    }

    private void RevealExplorerPath(IReadOnlyList<ExplorerNode> path)
    {
        ItemsControl parent = ObjectTree;
        foreach (var node in path)
        {
            int index = parent.Items.IndexOf(node);
            if (index < 0)
            {
                return;
            }
            parent.UpdateLayout();
            if (parent.ItemContainerGenerator.ContainerFromIndex(index) is not TreeViewItem)
            {
                FindItemsPanel(parent)?.BringIndexIntoViewPublic(index);
                parent.UpdateLayout();
            }
            if (parent.ItemContainerGenerator.ContainerFromIndex(index) is not TreeViewItem container)
            {
                return;
            }
            if (node != path[^1])
            {
                container.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            }
            parent = container;
        }
        var target = (TreeViewItem)parent;
        target.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
        target.BringIntoView();
        target.Focus();
    }

    private static VirtualizingPanel? FindItemsPanel(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is VirtualizingPanel { IsItemsHost: true } panel)
            {
                return panel;
            }
            if (child is not TreeViewItem && FindItemsPanel(child) is { } nested)
            {
                return nested;
            }
        }
        return null;
    }

    private sealed record ExplorerSearchSource(WorkbayServer Server, ExplorerNode Database,
        CancellationToken Lifetime, SqlCompletionCatalog? Revision);

    private sealed record ExplorerSearchDetails(IReadOnlyList<ExplorerSearchHit> Hits, bool Incomplete);

    private sealed record ExplorerSearchHit(ExplorerSearchSource Source, string Name, string Label,
        ExplorerNodeKind Kind, DatabaseObject? Item = null, CatalogPart? Part = null)
    {
        public string Location => $"{Source.Database.Name} · {Source.Server.TargetName}";
        public string Type => Part switch
        {
            CatalogPart.Columns => "Column",
            CatalogPart.Keys => "Key",
            CatalogPart.Constraints => "Constraint",
            CatalogPart.Triggers => "Trigger",
            CatalogPart.Indexes => "Index",
            _ => Item?.Kind.ToString() ?? Kind.ToString()
        };
    }
}
