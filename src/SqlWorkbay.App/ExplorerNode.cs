using System.Collections.ObjectModel;
using System.ComponentModel;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

internal enum ExplorerNodeKind
{
    Placeholder,
    Server,
    Folder,
    DatabasesFolder,
    Schema,
    TablesFolder,
    ViewsFolder,
    Database,
    Table,
    View,
    TableFolder,
    TableMember,
    RoutineFolder,
    Routine,
    ProcessList,
    QueryProfiler,
    Security,
    ServerDiagnostics
}

internal sealed class ExplorerNode(string NameArgument, ExplorerNodeKind KindArgument, DatabaseObject? ItemArgument = null) : INotifyPropertyChanged
{
    private bool ActiveState;
    private bool Expanded;
    private bool? SearchExpansion;
    private int LoadVersion;

    public string Name { get; private set; } = NameArgument;
    public IReadOnlyList<SqlTextSpan> SearchHighlights { get; private set; } = [];
    public ExplorerNodeKind Kind { get; } = KindArgument;
    public DatabaseObject? Item { get; private set; } = ItemArgument;
    internal WorkbayServer? Server { get; init; }
    public DatabaseIcon? Icon => Kind is ExplorerNodeKind.Server or ExplorerNodeKind.Database ? Server?.Provider.Icon : null;
    public string? Schema { get; private init; }
    public string? DatabaseName { get; private init; }
    public CatalogPart? TablePart { get; private init; }
    internal DatabaseObjectKind? RoutineKind { get; private init; }
    public CatalogMember? Member { get; private set; }
    internal ExplorerNode? Parent { get; private init; }
    internal bool IsIndex => Kind == ExplorerNodeKind.TableMember && Parent?.TablePart == CatalogPart.Indexes;
    public ObservableCollection<ExplorerNode> Children { get; } = [];
    public bool IsExpanded
    {
        get => Expanded;
        set
        {
            if (Expanded != value)
            {
                Expanded = value;
                if (SearchExpansion is null)
                {
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsTreeExpanded)));
                }
            }
        }
    }

    public bool IsTreeExpanded
    {
        get => SearchExpansion ?? IsExpanded;
        set
        {
            if (SearchExpansion is null)
            {
                IsExpanded = value;
            }
            else
            {
                SetSearchExpansion(value);
            }
        }
    }
    public bool NeedsLoad { get; private set; }
    public bool IsLoading { get; private set; }
    public string? Hint { get; private init; }
    public bool IsActive
    {
        get => ActiveState;
        set
        {
            if (ActiveState != value)
            {
                ActiveState = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetSearchHighlights(IReadOnlyList<SqlTextSpan> Highlights)
    {
        if (!SearchHighlights.SequenceEqual(Highlights))
        {
            SearchHighlights = Highlights;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SearchHighlights)));
        }
    }

    internal void SetSearchExpansion(bool? Value)
    {
        bool WasExpanded = IsTreeExpanded;
        SearchExpansion = Value;
        if (IsTreeExpanded != WasExpanded)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsTreeExpanded)));
        }
    }

    internal int BeginLoad(bool ShowPlaceholder)
    {
        IsLoading = true;
        if (ShowPlaceholder)
        {
            Children.Clear();
            Children.Add(new ExplorerNode("Loading…", ExplorerNodeKind.Placeholder));
        }
        return ++LoadVersion;
    }

    internal bool IsCurrentLoad(int Version) => Version == LoadVersion;

    internal void FinishLoad(int Version)
    {
        if (IsCurrentLoad(Version))
        {
            IsLoading = false;
        }
    }

    internal void ApplyRename(string NameArgument)
    {
        if (Member is { } MemberValue)
        {
            Member = MemberValue with { Name = NameArgument };
            Name = Member.DisplayName;
        }
        else
        {
            Name = NameArgument;
            if (Item is { } ItemValue)
            {
                RetargetObject(ItemValue with { Name = NameArgument });
            }
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
    }

    private void RetargetObject(DatabaseObject ItemArgument)
    {
        Item = ItemArgument;
        foreach (var Child in Children.Where(Child => Child.Item is not null))
        {
            Child.RetargetObject(ItemArgument);
        }
    }

    public void ShowLoadError(string Message)
    {
        Children.Clear();
        Children.Add(new ExplorerNode("Load failed. Expand to retry.", ExplorerNodeKind.Placeholder) { Hint = Message });
    }

    internal static ExplorerNode Database(string Name, WorkbayServer TargetServer)
    {
        var Node = new ExplorerNode(Name, ExplorerNodeKind.Database)
        {
            NeedsLoad = true,
            Server = TargetServer,
            DatabaseName = Name,
            Schema = TargetServer.Supports(DatabaseFeatures.Schemas) ? null : TargetServer.Provider.FixedSchema ?? Name
        };
        Node.Children.Add(new ExplorerNode("Loading…", ExplorerNodeKind.Placeholder));
        return Node;
    }

    public void SetObjects(IReadOnlyList<DatabaseObject> Objects, IReadOnlyList<string>? Schemas = null)
    {
        if (Schemas is null)
        {
            SetObjectFolders(Schema ?? Name, Objects);
        }
        else if (Schemas.Count == 0 && Objects.All(Item => Item.Schema.Length == 0))
        {
            SetObjectFolders("", Objects);
        }
        else
        {
            var Expanded = Children.Where(Child => Child.IsExpanded).Select(Child => Child.Schema).ToHashSet(StringComparer.Ordinal);
            Children.Clear();
            foreach (string SchemaValue in Schemas.Concat(Objects.Select(Item => Item.Schema)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var Child = new ExplorerNode(SchemaValue.Length == 0 ? "(default)" : SchemaValue, ExplorerNodeKind.Schema)
                {
                    Server = Server,
                    Schema = SchemaValue,
                    DatabaseName = DatabaseName,
                    IsExpanded = Expanded.Contains(SchemaValue)
                };
                Child.SetObjectFolders(SchemaValue, Objects.Where(Item => Item.Schema == SchemaValue));
                Children.Add(Child);
            }
        }
        NeedsLoad = false;
    }

    private void SetObjectFolders(string SchemaArgument, IEnumerable<DatabaseObject> Objects)
    {
        var Tables = new ExplorerNode(Server?.Provider.ObjectFolderName ?? "Tables", ExplorerNodeKind.TablesFolder)
        {
            Server = Server,
            DatabaseName = DatabaseName,
            Schema = SchemaArgument,
            IsExpanded = Children.FirstOrDefault(Child => Child.Kind == ExplorerNodeKind.TablesFolder)?.IsExpanded ?? false
        };
        var Views = new ExplorerNode("Views", ExplorerNodeKind.ViewsFolder)
        {
            Server = Server,
            DatabaseName = DatabaseName,
            Schema = SchemaArgument,
            IsExpanded = Children.FirstOrDefault(Child => Child.Kind == ExplorerNodeKind.ViewsFolder)?.IsExpanded ?? false
        };
        bool ShowViews = Server?.Supports(DatabaseFeatures.Views) != false;
        bool ShowRoutines = Server?.Supports(DatabaseFeatures.Routines) != false;
        var Procedures = ShowRoutines ? RoutineFolder("Stored Procedures", DatabaseObjectKind.Procedure, SchemaArgument) : null;
        var Functions = ShowRoutines ? RoutineFolder("Functions", DatabaseObjectKind.Function, SchemaArgument) : null;
        Children.Clear();
        Children.Add(Tables);
        Tables.UpdateCatalogObjects(Objects);
        if (ShowViews)
        {
            Children.Add(Views);
            Views.UpdateCatalogObjects(Objects);
        }
        if (Procedures is not null && Functions is not null)
        {
            Children.Add(Procedures);
            Children.Add(Functions);
        }
        NeedsLoad = false;
    }

    internal void UpdateCatalogObjects(IEnumerable<DatabaseObject> Objects)
    {
        if (Kind == ExplorerNodeKind.Schema)
        {
            foreach (var Folder in Children.Where(Child => Child.Kind is ExplorerNodeKind.TablesFolder or ExplorerNodeKind.ViewsFolder))
            {
                Folder.UpdateCatalogObjects(Objects);
            }
            return;
        }

        var ObjectKind = Kind == ExplorerNodeKind.TablesFolder
            ? Server?.Provider.PrimaryObjectKind ?? DatabaseObjectKind.Table
            : DatabaseObjectKind.View;
        var NodeKind = Kind == ExplorerNodeKind.TablesFolder ? ExplorerNodeKind.Table : ExplorerNodeKind.View;
        var Existing = Children.Where(Child => Child.Item is not null).ToDictionary(Child => Child.Item!);
        var Nodes = Objects.Where(Item => Item.Kind == ObjectKind && Item.Schema == Schema)
            .Select(Item => Existing.GetValueOrDefault(Item) ?? CreateNode(Item)).ToArray();
        UpdateChildren(Nodes);

        ExplorerNode CreateNode(DatabaseObject Item)
        {
            var Child = new ExplorerNode(Item.Name, NodeKind, Item)
            {
                NeedsLoad = Item.Kind != DatabaseObjectKind.Collection, Server = Server, Parent = this
            };
            if (Child.NeedsLoad)
            {
                Child.Children.Add(new ExplorerNode("Loading…", ExplorerNodeKind.Placeholder));
            }
            return Child;
        }
    }

    internal void UpdateChildren(IReadOnlyList<ExplorerNode> Nodes)
    {
        var Wanted = Nodes.ToHashSet();
        for (int Index = Children.Count - 1; Index >= 0; Index--)
        {
            if (!Wanted.Contains(Children[Index]))
            {
                Children.RemoveAt(Index);
            }
        }

        var Retained = Children.ToHashSet();
        for (int Index = 0; Index < Nodes.Count; Index++)
        {
            var Node = Nodes[Index];
            if (Index < Children.Count && Children[Index] == Node)
            {
                continue;
            }
            if (Retained.Contains(Node))
            {
                Children.Move(Children.IndexOf(Node), Index);
            }
            else
            {
                Children.Insert(Index, Node);
            }
        }
    }

    private ExplorerNode RoutineFolder(string Name, DatabaseObjectKind RoutineKindArgument, string SchemaArgument)
    {
        var Folder = new ExplorerNode(Name, ExplorerNodeKind.RoutineFolder)
        {
            Server = Server,
            DatabaseName = DatabaseName,
            Schema = SchemaArgument,
            RoutineKind = RoutineKindArgument,
            IsExpanded = Children.FirstOrDefault(Child => Child.RoutineKind == RoutineKindArgument)?.IsExpanded ?? false,
            NeedsLoad = true
        };
        Folder.Children.Add(new ExplorerNode("Loading…", ExplorerNodeKind.Placeholder));
        return Folder;
    }

    internal void SetRoutines(IReadOnlyList<DatabaseObject> Routines)
    {
        var Existing = Children.Where(Child => Child.Item is not null).ToDictionary(Child => Child.Item!);
        UpdateChildren(Routines.Count == 0 ? [new ExplorerNode("None visible", ExplorerNodeKind.Placeholder)] :
            Routines.Select(Routine => Existing.GetValueOrDefault(Routine) ??
                new ExplorerNode(Routine.Name, ExplorerNodeKind.Routine, Routine) { Server = Server }).ToArray());
        NeedsLoad = false;
    }

    public void SetTableFolders()
    {
        Children.Clear();
        var Parts = Server?.TableParts(Item?.Kind ?? DatabaseObjectKind.Table) ?? Enum.GetValues<CatalogPart>();
        foreach (var Part in Parts)
        {
            var Folder = new ExplorerNode(Part.ToString(), ExplorerNodeKind.TableFolder, Item)
            {
                TablePart = Part,
                Server = Server,
                Parent = this,
                NeedsLoad = true
            };
            Folder.Children.Add(new ExplorerNode("Loading…", ExplorerNodeKind.Placeholder));
            Children.Add(Folder);
        }
        NeedsLoad = false;
    }

    internal ExplorerNode IndexMenuNode(CatalogMember Index, ExplorerNode? Folder) => new(Index.DisplayName, ExplorerNodeKind.TableMember, Item)
    {
        Member = Index,
        Server = Server,
        Parent = Folder ?? new ExplorerNode("Indexes", ExplorerNodeKind.TableFolder, Item)
        {
            TablePart = CatalogPart.Indexes,
            Server = Server,
            Parent = this,
            NeedsLoad = true
        }
    };

    public void SetTableMembers(IReadOnlyList<CatalogMember> Members)
    {
        var Existing = Children.Where(Child => Child.Member is not null).ToDictionary(Child => Child.Member!);
        var Nodes = Members.Select(MemberValue => Existing.GetValueOrDefault(MemberValue) ??
            new ExplorerNode(MemberValue.DisplayName, ExplorerNodeKind.TableMember, Item)
        {
            Member = MemberValue,
            Server = Server,
            Parent = this
        }).ToArray();
        UpdateChildren(Nodes.Length == 0 ? [new ExplorerNode("None", ExplorerNodeKind.Placeholder)] : Nodes);
        NeedsLoad = false;
    }
}
