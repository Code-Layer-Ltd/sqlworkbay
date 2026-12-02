using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class MainWindow
{
    private const int ExplorerSearchLimit = 200;
    private readonly Dictionary<ExplorerSearchSource, ExplorerDatabaseContents> ExplorerCatalogs = [];
    private readonly Dictionary<ExplorerSearchSource, ExplorerSearchDetails> ExplorerDetails = [];
    private ExplorerSearchSource[] ExplorerSearchSources = [];
    private CancellationTokenSource? ExplorerSearchRequest;
    private string? ExplorerSearchFilter;

    private void ExplorerSearchChanged(object Sender, TextChangedEventArgs E)
    {
        if (ExplorerSearchPanel is not null)
        {
            UpdateExplorerActions();
        }
    }

    private void UpdateExplorerSearch()
    {
        string Text = ExplorerSearchInput.Text.Trim();
        bool ShowSearch = !IsClosing && ObjectTree.IsEnabled && Text.Length > 0;
        ExplorerSearchPanel.Visibility = ShowSearch ? Visibility.Visible : Visibility.Collapsed;
        ObjectTree.Visibility = ShowSearch ? Visibility.Hidden : Visibility.Visible;

        if (!ShowSearch && ExplorerSearchFilter is null && ExplorerCatalogs.Count == 0)
        {
            return;
        }
        var Sources = Servers.Where(Server => Server.ExplorerLifetime is not null)
            .SelectMany(Server => Server.DatabaseNodes.Values.Select(Database =>
                new ExplorerSearchSource(Server, Database, Server.ExplorerLifetime!.Token, Server.Completion))).ToArray();
        bool SourcesChanged = !ExplorerSearchSources.SequenceEqual(Sources);
        if (SourcesChanged)
        {
            var Current = Sources.ToHashSet();
            foreach (var Source in ExplorerCatalogs.Keys.Where(Source => !Current.Contains(Source)).ToArray())
            {
                ExplorerCatalogs.Remove(Source);
                ExplorerDetails.Remove(Source);
            }
            ExplorerSearchSources = Sources;
        }
        if (!SourcesChanged && ExplorerSearchFilter == (ShowSearch ? Text : null))
        {
            return;
        }

        ExplorerSearchRequest?.Cancel();
        ExplorerSearchRequest = null;
        ExplorerSearchFilter = ShowSearch ? Text : null;
        ExplorerSearchResults.ItemsSource = null;
        if (ShowSearch)
        {
            ExplorerSearchScopeLabel.Text = "All connected databases";
            _ = SearchExplorerAsync(Sources, Text);
        }
    }

    private async Task SearchExplorerAsync(ExplorerSearchSource[] Sources, string Text)
    {
        using var Request = new CancellationTokenSource();
        var Token = Request.Token;
        ExplorerSearchRequest = Request;
        var Hits = new List<ExplorerSearchHit>();
        bool Incomplete = false;
        try
        {
            foreach (var Source in Sources)
            {
                Add(new ExplorerSearchHit(Source, Source.Database.Name, Source.Database.Name, ExplorerNodeKind.Database));
            }
            ShowExplorerSearchResults(Hits, Searching: true, Incomplete);
            await Task.Delay(180, Token);

            var Catalogs = new List<(ExplorerSearchSource Source, ExplorerDatabaseContents Contents)>();
            foreach (var Group in Sources.Chunk(4))
            {
                var Loaded = await Task.WhenAll(Group.Select(Source => ReadSearchCatalogAsync(Source, Token)));
                Token.ThrowIfCancellationRequested();
                foreach (var (Source, Contents) in Loaded)
                {
                    if (Contents is null)
                    {
                        Incomplete = true;
                        continue;
                    }
                    Catalogs.Add((Source, Contents));
                    foreach (string Schema in Contents.Schemas ?? [])
                    {
                        if (Schema.Length > 0)
                        {
                            Add(new ExplorerSearchHit(Source, Schema, Schema, ExplorerNodeKind.Schema));
                        }
                    }
                    foreach (var Item in Contents.Objects)
                    {
                        Add(new ExplorerSearchHit(Source, Item.Name, ObjectLabel(Source, Item),
                            Item.Kind == DatabaseObjectKind.View ? ExplorerNodeKind.View : ExplorerNodeKind.Table, Item));
                    }
                }
                ShowExplorerSearchResults(Hits, Searching: true, Incomplete);
            }

            foreach (var (Source, Contents) in Catalogs)
            {
                if (Hits.Count > ExplorerSearchLimit)
                {
                    break;
                }
                if (!ExplorerDetails.TryGetValue(Source, out var Details))
                {
                    using var Load = CancellationTokenSource.CreateLinkedTokenSource(Source.Lifetime, Token);
                    try
                    {
                        Details = await ReadExplorerSearchDetailsAsync(Source, Contents, Load.Token);
                    }
                    catch (OperationCanceledException) when (Source.Lifetime.IsCancellationRequested)
                    {
                        continue;
                    }
                    Token.ThrowIfCancellationRequested();
                    ExplorerDetails[Source] = Details;
                }
                Incomplete |= Details.Incomplete;
                foreach (var Hit in Details.Hits)
                {
                    Add(Hit);
                }
                ShowExplorerSearchResults(Hits, Searching: true, Incomplete);
            }

            Token.ThrowIfCancellationRequested();
            ShowExplorerSearchResults(Hits, Searching: false, Incomplete);
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(ExplorerSearchRequest, Request))
            {
                ExplorerSearchRequest = null;
            }
        }

        void Add(ExplorerSearchHit Hit)
        {
            if (Hits.Count <= ExplorerSearchLimit && (Hit.Name.Contains(Text, StringComparison.OrdinalIgnoreCase) ||
                (Text.Contains('.') && $"{Hit.Source.Database.Name}.{Hit.Label}".Contains(Text, StringComparison.OrdinalIgnoreCase))))
            {
                Hits.Add(Hit);
            }
        }
    }

    private async Task<(ExplorerSearchSource Source, ExplorerDatabaseContents? Contents)> ReadSearchCatalogAsync(
        ExplorerSearchSource Source, CancellationToken Token)
    {
        if (ExplorerCatalogs.TryGetValue(Source, out var Cached))
        {
            return (Source, Cached);
        }
        using var Load = CancellationTokenSource.CreateLinkedTokenSource(Source.Lifetime, Token);
        try
        {
            var Contents = await ReadExplorerDatabaseAsync(Source.Server, Source.Database.Name, Load.Token);
            Load.Token.ThrowIfCancellationRequested();
            ExplorerCatalogs[Source] = Contents;
            return (Source, Contents);
        }
        catch (Exception) when (!Token.IsCancellationRequested)
        {
            return (Source, null);
        }
    }

    private static async Task<ExplorerSearchDetails> ReadExplorerSearchDetailsAsync(ExplorerSearchSource Source,
        ExplorerDatabaseContents Contents, CancellationToken Token)
    {
        var Hits = new List<ExplorerSearchHit>();
        bool Incomplete = false;
        IReadOnlyList<CatalogMemberPath>? Members = null;
        try
        {
            Members = await Source.Server.Connection.ListMemberPathsAsync(Source.Database.Name, Token);
        }
        catch (Exception) when (!Token.IsCancellationRequested)
        {
            // Some connections only allow the per-object metadata requests.
        }
        if (Members is not null)
        {
            Hits.AddRange(Members.Select(Path => MemberHit(Path.Item, Path.Part, Path.Name)));
        }
        else
        {
            foreach (var Group in Contents.Objects.Chunk(4))
            {
                var Results = await Task.WhenAll(Group.Select(ReadMembersAsync));
                foreach (var Result in Results)
                {
                    Hits.AddRange(Result.Hits);
                    Incomplete |= Result.Incomplete;
                }
            }
        }

        if (Source.Server.Supports(DatabaseFeatures.Routines))
        {
            foreach (string Schema in Contents.Schemas ?? [Source.Database.Name])
            {
                foreach (var Kind in new[] { DatabaseObjectKind.Procedure, DatabaseObjectKind.Function })
                {
                    try
                    {
                        var Routines = await Source.Server.Connection.ListRoutinesAsync(Source.Database.Name, Schema, Kind, Token);
                        Hits.AddRange(Routines.Select(Item => new ExplorerSearchHit(Source, Item.Name, ObjectLabel(Source, Item),
                            ExplorerNodeKind.Routine, Item)));
                    }
                    catch (Exception) when (!Token.IsCancellationRequested)
                    {
                        Incomplete = true;
                    }
                }
            }
        }
        Token.ThrowIfCancellationRequested();
        return new ExplorerSearchDetails(Hits.Distinct().ToArray(), Incomplete);

        ExplorerSearchHit MemberHit(DatabaseObject Item, CatalogPart Part, string Name) =>
            new(Source, Name, $"{ObjectLabel(Source, Item)}.{Name}", ExplorerNodeKind.TableMember, Item, Part);

        async Task<ExplorerSearchDetails> ReadMembersAsync(DatabaseObject Item)
        {
            var Matches = new List<ExplorerSearchHit>();
            bool Failed = false;
            foreach (var Part in Source.Server.TableParts(Item.Kind))
            {
                try
                {
                    var Entries = await Source.Server.ListTableMembersAsync(Item, Part, Token);
                    Matches.AddRange(Entries.Select(Member => MemberHit(Item, Part, Member.Name)));
                }
                catch (Exception) when (!Token.IsCancellationRequested)
                {
                    Failed = true;
                }
            }
            return new ExplorerSearchDetails(Matches, Failed);
        }
    }

    private static string ObjectLabel(ExplorerSearchSource Source, DatabaseObject Item) =>
        Source.Server.Supports(DatabaseFeatures.Schemas) && Item.Schema.Length > 0 ? $"{Item.Schema}.{Item.Name}" : Item.Name;

    private void ShowExplorerSearchResults(List<ExplorerSearchHit> Hits, bool Searching, bool Incomplete)
    {
        var Previous = ExplorerSearchResults.SelectedItem as ExplorerSearchHit;
        if (ExplorerSearchResults.Items.Count != Math.Min(Hits.Count, ExplorerSearchLimit))
        {
            var Visible = Hits.Take(ExplorerSearchLimit).ToArray();
            ExplorerSearchResults.ItemsSource = Visible;
            ExplorerSearchResults.SelectedItem = Visible.FirstOrDefault(Hit => Hit == Previous) ?? Visible.FirstOrDefault();
        }
        ExplorerSearchStatus.Text = (Hits.Count, searching: Searching) switch
        {
            ( > ExplorerSearchLimit, _) => $"First {ExplorerSearchLimit:N0} matches. Refine the search to narrow the results.",
            (0, true) => "Searching…",
            (_, true) => $"Searching… {Hits.Count:N0} found",
            (0, false) => "No matching objects.",
            (1, false) => "1 match",
            _ => $"{Hits.Count:N0} matches"
        };
        if (Incomplete && !Searching)
        {
            ExplorerSearchStatus.Text += Environment.NewLine + "Some metadata could not be searched.";
        }
    }

    private void ClearExplorerSearch(object Sender, RoutedEventArgs E)
    {
        ExplorerSearchInput.Clear();
        ExplorerSearchInput.Focus();
    }

    private async void ExplorerSearchKeyDownAsync(object Sender, KeyEventArgs E)
    {
        if (E.Key == Key.Escape && ExplorerSearchInput.Text.Length > 0)
        {
            ClearExplorerSearch(Sender, E);
            E.Handled = true;
        }
        else if (E.Key == Key.Enter && ExplorerSearchResults.SelectedItem is ExplorerSearchHit Hit)
        {
            E.Handled = true;
            await RevealExplorerSearchHitAsync(Hit);
        }
        else if (E.Key == Key.Down && ReferenceEquals(Sender, ExplorerSearchInput) &&
            ExplorerSearchResults.SelectedItem is ExplorerSearchHit First)
        {
            ExplorerSearchResults.ScrollIntoView(First);
            ExplorerSearchResults.UpdateLayout();
            (ExplorerSearchResults.ItemContainerGenerator.ContainerFromItem(First) as ListBoxItem)?.Focus();
            E.Handled = true;
        }
    }

    private async void RevealExplorerSearchResultAsync(object Sender, MouseButtonEventArgs E)
    {
        if (E.ChangedButton == MouseButton.Left &&
            FindAncestor<ListBoxItem>(E.OriginalSource as DependencyObject)?.DataContext is ExplorerSearchHit Hit)
        {
            E.Handled = true;
            await RevealExplorerSearchHitAsync(Hit);
        }
    }

    private async Task RevealExplorerSearchHitAsync(ExplorerSearchHit Hit)
    {
        var Source = Hit.Source;
        if (!ExplorerSearchSources.Contains(Source) || Source.Server.Root is not { } Root ||
            Root.Children.FirstOrDefault(Node => Node.Kind == ExplorerNodeKind.DatabasesFolder) is not { } Databases ||
            !Databases.Children.Contains(Source.Database))
        {
            return;
        }
        string? Text = ExplorerSearchFilter;
        var Path = new List<ExplorerNode> { Root, Databases, Source.Database };
        try
        {
            if (Hit.Kind != ExplorerNodeKind.Database && !await AppendExplorerObjectPathAsync(Path, Hit))
            {
                if (ExplorerSearchFilter == Text)
                {
                    ExplorerSearchStatus.Text = "This object could not be opened. Refresh Object Explorer and try again.";
                }
                return;
            }
        }
        catch (OperationCanceledException) when (Source.Lifetime.IsCancellationRequested)
        {
            return;
        }
        if (ExplorerSearchFilter == Text && ExplorerSearchSources.Contains(Source))
        {
            ExplorerSearchInput.Clear();
            RevealExplorerPath(Path);
        }
    }

    private async Task<bool> AppendExplorerObjectPathAsync(List<ExplorerNode> Path, ExplorerSearchHit Hit)
    {
        var Source = Hit.Source;
        var Database = Source.Database;
        var Token = Source.Lifetime;
        string SchemaName = Hit.Item?.Schema ?? Hit.Name;
        var Schema = FindSchema();
        ExplorerCatalogs.TryGetValue(Source, out var Contents);
        if (Contents is not null && (Database.NeedsLoad || (Schema is null && Contents.Schemas is not null &&
            (Contents.Schemas.Contains(SchemaName, StringComparer.Ordinal) || (SchemaName.Length > 0 &&
                Contents.Objects.Any(Item => Item.Schema == SchemaName))))))
        {
            int Version = Database.BeginLoad(ShowPlaceholder: false);
            Database.SetObjects(Contents.Objects, Contents.Schemas);
            Database.FinishLoad(Version);
            Schema = FindSchema();
        }

        if (Schema is not null)
        {
            Path.Add(Schema);
        }
        if (Hit.Item is not { } Item)
        {
            return Schema is not null;
        }
        var Parent = Schema ?? Database;
        var Folder = Parent.Children.FirstOrDefault(Node => Item.Kind switch
        {
            DatabaseObjectKind.Table or DatabaseObjectKind.Collection => Node.Kind == ExplorerNodeKind.TablesFolder,
            DatabaseObjectKind.View => Node.Kind == ExplorerNodeKind.ViewsFolder,
            _ => Node.RoutineKind == Item.Kind
        });
        if (Folder is null)
        {
            return false;
        }
        Path.Add(Folder);
        var Target = Folder.Children.FirstOrDefault(Node => Node.Item == Item);
        if (Target is null)
        {
            if (Folder.Kind == ExplorerNodeKind.RoutineFolder)
            {
                await LoadExplorerNodeAsync(Source.Server, Folder, Token);
            }
            else if (Contents is not null)
            {
                Folder.UpdateCatalogObjects(Contents.Objects);
            }
            Target = Folder.Children.FirstOrDefault(Node => Node.Item == Item);
        }
        if (Target is null)
        {
            return false;
        }
        Path.Add(Target);
        if (Hit.Part is not { } Part)
        {
            return true;
        }
        if (Target.NeedsLoad)
        {
            Target.SetTableFolders();
        }
        if (Target.Children.FirstOrDefault(Node => Node.TablePart == Part) is not { } PartFolder)
        {
            return false;
        }
        var Member = PartFolder.Children.FirstOrDefault(Node => Node.Member?.Name == Hit.Name);
        if (Member is null)
        {
            await LoadExplorerNodeAsync(Source.Server, PartFolder, Token);
            Member = PartFolder.Children.FirstOrDefault(Node => Node.Member?.Name == Hit.Name);
        }
        if (Member is null)
        {
            return false;
        }
        Path.Add(PartFolder);
        Path.Add(Member);
        return true;

        ExplorerNode? FindSchema() => Database.Children.FirstOrDefault(Node => Node.Kind == ExplorerNodeKind.Schema &&
            Node.Schema == SchemaName);
    }

    private void RevealExplorerPath(IReadOnlyList<ExplorerNode> Path)
    {
        ItemsControl Parent = ObjectTree;
        foreach (var Node in Path)
        {
            int Index = Parent.Items.IndexOf(Node);
            if (Index < 0)
            {
                return;
            }
            Parent.UpdateLayout();
            if (Parent.ItemContainerGenerator.ContainerFromIndex(Index) is not TreeViewItem)
            {
                FindItemsPanel(Parent)?.BringIndexIntoViewPublic(Index);
                Parent.UpdateLayout();
            }
            if (Parent.ItemContainerGenerator.ContainerFromIndex(Index) is not TreeViewItem Container)
            {
                return;
            }
            if (Node != Path[^1])
            {
                Container.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            }
            Parent = Container;
        }
        var Target = (TreeViewItem)Parent;
        Target.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
        Target.BringIntoView();
        Target.Focus();
    }

    private static VirtualizingPanel? FindItemsPanel(DependencyObject Parent)
    {
        for (int I = 0; I < VisualTreeHelper.GetChildrenCount(Parent); I++)
        {
            var Child = VisualTreeHelper.GetChild(Parent, I);
            if (Child is VirtualizingPanel { IsItemsHost: true } Panel)
            {
                return Panel;
            }
            if (Child is not TreeViewItem && FindItemsPanel(Child) is { } Nested)
            {
                return Nested;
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
