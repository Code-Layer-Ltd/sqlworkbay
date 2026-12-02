using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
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
    private ICollectionView? ExplorerFilteredRoots;
    private HashSet<ExplorerNode> ExplorerVisibleRoots = [];
    private Dictionary<ExplorerNode, HashSet<ExplorerNode>> ExplorerVisibleChildren = [];
    private IReadOnlyList<ExplorerNode>? ExplorerBrowseSelection;
    private IReadOnlyList<ExplorerNode>? ExplorerFirstMatch;

    private void ExplorerSearchChanged(object Sender, TextChangedEventArgs E)
    {
        if (ObjectTree is not null)
        {
            UpdateExplorerActions();
        }
    }

    private void UpdateExplorerSearch()
    {
        string Text = ExplorerSearchInput.Text.Trim();
        bool ShowSearch = !IsClosing && ObjectTree.IsEnabled && Text.Length > 0;
        ExplorerSearchStatus.Visibility = ShowSearch ? Visibility.Visible : Visibility.Collapsed;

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

        bool WasSearching = ExplorerSearchFilter is not null;
        if (ShowSearch && !WasSearching && ObjectTree.SelectedItem is ExplorerNode Selected &&
            ObjectTree.ItemsSource is IEnumerable<ExplorerNode> Roots)
        {
            var Path = new List<ExplorerNode>();
            if (FindExplorerPath(Roots, Selected, Path))
            {
                ExplorerBrowseSelection = Path;
            }
        }

        ExplorerSearchRequest?.Cancel();
        ExplorerSearchRequest = null;
        ExplorerSearchFilter = ShowSearch ? Text : null;
        ExplorerFirstMatch = null;
        if (ShowSearch)
        {
            _ = SearchExplorerAsync(Sources, Text);
        }
        else if (WasSearching)
        {
            RestoreExplorerTree();
        }
    }

    private async Task SearchExplorerAsync(ExplorerSearchSource[] Sources, string Text)
    {
        using var Request = new CancellationTokenSource();
        var Token = Request.Token;
        ExplorerSearchRequest = Request;
        var Hits = new List<ExplorerSearchHit>();
        var Paths = new List<IReadOnlyList<ExplorerNode>>();
        var Highlights = new Dictionary<ExplorerNode, List<SqlTextSpan>>();
        int ResolvedHits = 0;
        int DisplayedPaths = -1;
        bool Incomplete = false;
        try
        {
            foreach (var Source in Sources)
            {
                Add(new ExplorerSearchHit(Source, Source.Database.Name, Source.Database.Name, ExplorerNodeKind.Database));
            }
            await ShowResultsAsync(Searching: true);
            if (Sources.Any(Source => !ExplorerCatalogs.ContainsKey(Source) || !ExplorerDetails.ContainsKey(Source)))
            {
                await Task.Delay(180, Token);
            }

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
                await ShowResultsAsync(Searching: true);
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
                await ShowResultsAsync(Searching: true);
            }

            Token.ThrowIfCancellationRequested();
            await ShowResultsAsync(Searching: false);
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

        async Task ShowResultsAsync(bool Searching)
        {
            int Visible = Math.Min(Hits.Count, ExplorerSearchLimit);
            while (ResolvedHits < Visible)
            {
                Token.ThrowIfCancellationRequested();
                var Hit = Hits[ResolvedHits++];
                var Path = await ReadExplorerSearchPathAsync(Hit, Token);
                if (Path is not null)
                {
                    Paths.Add(Path);
                    AddExplorerHighlights(Path, Hit, Text, Highlights);
                }
                else
                {
                    Incomplete = true;
                }
            }
            Token.ThrowIfCancellationRequested();
            if (DisplayedPaths != Paths.Count)
            {
                ShowExplorerSearchPaths(Paths, Highlights);
                DisplayedPaths = Paths.Count;
            }
            UpdateExplorerSearchStatus(Paths.Count, Hits.Count > ExplorerSearchLimit, Searching, Incomplete);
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

    private void ShowExplorerSearchPaths(List<IReadOnlyList<ExplorerNode>> Paths, Dictionary<ExplorerNode, List<SqlTextSpan>> Highlights)
    {
        var Roots = new HashSet<ExplorerNode>();
        var Children = new Dictionary<ExplorerNode, HashSet<ExplorerNode>>();
        foreach (var Path in Paths)
        {
            Roots.Add(Path[0]);
            for (int I = 1; I < Path.Count; I++)
            {
                var Parent = Path[I - 1];
                if (!Children.TryGetValue(Parent, out var Visible))
                {
                    Visible = [];
                    Children.Add(Parent, Visible);
                }
                Visible.Add(Path[I]);
            }
        }

        var PreviousNodes = VisibleExplorerNodes(ExplorerVisibleRoots, ExplorerVisibleChildren);
        var VisibleNodes = VisibleExplorerNodes(Roots, Children);
        foreach (var Node in PreviousNodes.Except(VisibleNodes))
        {
            Node.SetSearchExpansion(null);
            Node.SetSearchHighlights([]);
        }
        foreach (var Previous in ExplorerVisibleChildren.Keys.Except(Children.Keys))
        {
            CollectionViewSource.GetDefaultView(Previous.Children).Filter = null;
        }
        foreach (var (Node, Visible) in Children)
        {
            if (!ExplorerVisibleChildren.TryGetValue(Node, out var Previous) || !Visible.SetEquals(Previous))
            {
                CollectionViewSource.GetDefaultView(Node.Children).Filter = Entry => Entry is ExplorerNode Child && Visible.Contains(Child);
            }
        }

        var RootView = ObjectTree.ItemsSource is { } Items ? CollectionViewSource.GetDefaultView(Items) : null;
        if (!ReferenceEquals(RootView, ExplorerFilteredRoots))
        {
            if (ExplorerFilteredRoots is not null)
            {
                ExplorerFilteredRoots.Filter = null;
            }
            ExplorerFilteredRoots = RootView;
        }
        if (RootView is not null && (RootView.Filter is null || !Roots.SetEquals(ExplorerVisibleRoots)))
        {
            RootView.Filter = Entry => Entry is ExplorerNode Node && Roots.Contains(Node);
        }
        foreach (var Node in VisibleNodes)
        {
            Node.SetSearchHighlights(Highlights.TryGetValue(Node, out var Matches) ? MergeExplorerHighlights(Matches) : []);
            bool HasMatchingChildren = Children.ContainsKey(Node);
            if (!PreviousNodes.Contains(Node) || HasMatchingChildren != ExplorerVisibleChildren.ContainsKey(Node))
            {
                Node.SetSearchExpansion(HasMatchingChildren);
            }
        }
        ExplorerVisibleRoots = Roots;
        ExplorerVisibleChildren = Children;
        ExplorerFirstMatch = Paths.Count == 0 ? null : Paths[0];
    }

    private static void AddExplorerHighlights(IReadOnlyList<ExplorerNode> Path, ExplorerSearchHit Hit, string Text,
        Dictionary<ExplorerNode, List<SqlTextSpan>> Highlights)
    {
        if (Hit.Name.Contains(Text, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var Match in FindMatches(Hit.Name, Text))
            {
                Add(Path[^1], Match);
            }
            return;
        }

        var Parts = Path.Where(Node => Node.Kind is ExplorerNodeKind.Database or ExplorerNodeKind.Table or
            ExplorerNodeKind.View or ExplorerNodeKind.Routine or ExplorerNodeKind.TableMember ||
            Node is { Kind: ExplorerNodeKind.Schema, Schema.Length: > 0 }).ToArray();
        string Qualified = string.Join('.', Parts.Select(Node => Node.Member?.Name ?? Node.Name));
        foreach (var Match in FindMatches(Qualified, Text))
        {
            int Offset = 0;
            foreach (var Part in Parts)
            {
                int End = Offset + (Part.Member?.Name ?? Part.Name).Length;
                int Start = Math.Max(Offset, Match.Start);
                int Length = Math.Min(End, Match.End) - Start;
                if (Length > 0)
                {
                    Add(Part, new SqlTextSpan(Start - Offset, Length));
                }
                Offset = End + 1;
            }
        }

        void Add(ExplorerNode Node, SqlTextSpan Match)
        {
            if (!Highlights.TryGetValue(Node, out var Matches))
            {
                Matches = [];
                Highlights.Add(Node, Matches);
            }
            Matches.Add(Match);
        }
    }

    private static IEnumerable<SqlTextSpan> FindMatches(string Name, string Filter)
    {
        int Start = Name.IndexOf(Filter, StringComparison.OrdinalIgnoreCase);
        while (Start >= 0)
        {
            yield return new SqlTextSpan(Start, Filter.Length);
            Start = Name.IndexOf(Filter, Start + Filter.Length, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static List<SqlTextSpan> MergeExplorerHighlights(List<SqlTextSpan> Matches)
    {
        Matches.Sort((Left, Right) => Left.Start.CompareTo(Right.Start));
        var Merged = new List<SqlTextSpan>();
        foreach (var Match in Matches)
        {
            if (Merged.Count == 0 || Match.Start > Merged[^1].End)
            {
                Merged.Add(Match);
            }
            else
            {
                var Previous = Merged[^1];
                Merged[^1] = new SqlTextSpan(Previous.Start, Math.Max(Previous.End, Match.End) - Previous.Start);
            }
        }
        return Merged;
    }

    private void UpdateExplorerSearchStatus(int Count, bool Limited, bool Searching, bool Incomplete)
    {
        ExplorerSearchStatus.Text = (Count, Limited, Searching) switch
        {
            (_, true, _) => $"First {ExplorerSearchLimit:N0} matches. Refine the search to narrow the results.",
            (0, _, true) => "Searching…",
            (_, _, true) => $"Searching… {Count:N0} found",
            (0, _, false) => "No matching objects.",
            (1, _, false) => "1 match",
            _ => $"{Count:N0} matches"
        };
        if (Incomplete && !Searching)
        {
            ExplorerSearchStatus.Text += Environment.NewLine + "Some metadata could not be searched.";
        }
    }

    private static HashSet<ExplorerNode> VisibleExplorerNodes(HashSet<ExplorerNode> Roots,
        Dictionary<ExplorerNode, HashSet<ExplorerNode>> Children) => Roots.Concat(Children.Values.SelectMany(Items => Items)).ToHashSet();

    private void RestoreExplorerTree()
    {
        foreach (var Node in VisibleExplorerNodes(ExplorerVisibleRoots, ExplorerVisibleChildren))
        {
            Node.SetSearchExpansion(null);
            Node.SetSearchHighlights([]);
        }
        foreach (var Node in ExplorerVisibleChildren.Keys)
        {
            CollectionViewSource.GetDefaultView(Node.Children).Filter = null;
        }
        if (ExplorerFilteredRoots is not null)
        {
            ExplorerFilteredRoots.Filter = null;
            ExplorerFilteredRoots = null;
        }
        ExplorerVisibleChildren.Clear();
        ExplorerVisibleRoots.Clear();

        var Selected = ExplorerBrowseSelection;
        ExplorerBrowseSelection = null;
        if (!IsClosing && Selected is not null)
        {
            RevealExplorerPath(Selected, Focus: false);
        }
    }

    private static bool FindExplorerPath(IEnumerable<ExplorerNode> Nodes, ExplorerNode Target, List<ExplorerNode> Path)
    {
        foreach (var Node in Nodes)
        {
            Path.Add(Node);
            if (Node == Target || FindExplorerPath(Node.Children, Target, Path))
            {
                return true;
            }
            Path.RemoveAt(Path.Count - 1);
        }
        return false;
    }

    private void ClearExplorerSearch(object Sender, RoutedEventArgs E)
    {
        ExplorerSearchInput.Clear();
        ExplorerSearchInput.Focus();
    }

    private void ExplorerSearchKeyDown(object Sender, KeyEventArgs E)
    {
        if (E.Key == Key.Escape && ExplorerSearchInput.Text.Length > 0)
        {
            ClearExplorerSearch(Sender, E);
            E.Handled = true;
        }
        else if (E.Key is Key.Enter or Key.Down && ExplorerFirstMatch is { } Path)
        {
            E.Handled = true;
            RevealExplorerPath(Path);
        }
    }

    private async Task<IReadOnlyList<ExplorerNode>?> ReadExplorerSearchPathAsync(ExplorerSearchHit Hit, CancellationToken Token)
    {
        var Source = Hit.Source;
        if (!ExplorerSearchSources.Contains(Source) || Source.Server.Root is not { } Root ||
            Root.Children.FirstOrDefault(Node => Node.Kind == ExplorerNodeKind.DatabasesFolder) is not { } Databases ||
            !Databases.Children.Contains(Source.Database))
        {
            return null;
        }
        using var Load = CancellationTokenSource.CreateLinkedTokenSource(Source.Lifetime, Token);
        var Path = new List<ExplorerNode> { Root, Databases, Source.Database };
        try
        {
            return Hit.Kind == ExplorerNodeKind.Database || await AppendExplorerObjectPathAsync(Path, Hit, Load.Token)
                ? Path : null;
        }
        catch (Exception)
        {
            Token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private async Task<bool> AppendExplorerObjectPathAsync(List<ExplorerNode> Path, ExplorerSearchHit Hit, CancellationToken Token)
    {
        var Source = Hit.Source;
        var Database = Source.Database;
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
                await LoadExplorerNodeAsync(Source.Server, Folder, Token, Refresh: true);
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
            await LoadExplorerNodeAsync(Source.Server, PartFolder, Token, Refresh: true);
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

    private void RevealExplorerPath(IReadOnlyList<ExplorerNode> Path, bool Focus = true)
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
        if (Focus)
        {
            Target.Focus();
        }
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
        ExplorerNodeKind Kind, DatabaseObject? Item = null, CatalogPart? Part = null);
}
