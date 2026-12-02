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

internal sealed class ExplorerNode(string name, ExplorerNodeKind kind, DatabaseObject? item = null) : INotifyPropertyChanged
{
    private bool _isActive;
    private int _loadVersion;

    public string Name { get; private set; } = name;
    public ExplorerNodeKind Kind { get; } = kind;
    public DatabaseObject? Item { get; private set; } = item;
    internal WorkbayServer? Server { get; init; }
    public DatabaseEngine? IconEngine => Kind is ExplorerNodeKind.Server or ExplorerNodeKind.Database ? Server?.Engine : null;
    public string? Schema { get; private init; }
    public string? DatabaseName { get; private init; }
    public CatalogPart? TablePart { get; private init; }
    internal DatabaseObjectKind? RoutineKind { get; private init; }
    public CatalogMember? Member { get; private set; }
    internal ExplorerNode? Parent { get; private init; }
    public ObservableCollection<ExplorerNode> Children { get; } = [];
    public bool IsExpanded { get; set; }
    public bool NeedsLoad { get; private set; }
    public bool IsLoading { get; private set; }
    public string? Hint { get; private init; }
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal int BeginLoad(bool showPlaceholder)
    {
        IsLoading = true;
        if (showPlaceholder)
        {
            Children.Clear();
            Children.Add(new ExplorerNode("Loading…", ExplorerNodeKind.Placeholder));
        }
        return ++_loadVersion;
    }

    internal bool IsCurrentLoad(int version) => version == _loadVersion;

    internal void FinishLoad(int version)
    {
        if (IsCurrentLoad(version))
        {
            IsLoading = false;
        }
    }

    internal void ApplyRename(string name)
    {
        if (Member is { } member)
        {
            Member = member with { Name = name };
            Name = Member.DisplayName;
        }
        else if (Item is { } item)
        {
            Name = name;
            RetargetObject(item with { Name = name });
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
    }

    private void RetargetObject(DatabaseObject item)
    {
        Item = item;
        foreach (var child in Children.Where(child => child.Item is not null))
        {
            child.RetargetObject(item);
        }
    }

    public void ShowLoadError(string message)
    {
        Children.Clear();
        Children.Add(new ExplorerNode("Load failed. Expand to retry.", ExplorerNodeKind.Placeholder) { Hint = message });
    }

    internal static ExplorerNode Database(string name, WorkbayServer server)
    {
        var node = new ExplorerNode(name, ExplorerNodeKind.Database)
        {
            NeedsLoad = true, Server = server, DatabaseName = name,
            Schema = server.Supports(DatabaseFeatures.Schemas) ? null : server.Provider.FixedSchema ?? name
        };
        node.Children.Add(new ExplorerNode("Loading…", ExplorerNodeKind.Placeholder));
        return node;
    }

    public void SetObjects(IReadOnlyList<DatabaseObject> objects, IReadOnlyList<string>? schemas = null)
    {
        if (schemas is null)
        {
            SetObjectFolders(Schema ?? Name, objects);
        }
        else if (schemas.Count == 0 && objects.All(item => item.Schema.Length == 0))
        {
            SetObjectFolders("", objects);
        }
        else
        {
            var expanded = Children.Where(child => child.IsExpanded).Select(child => child.Schema).ToHashSet(StringComparer.Ordinal);
            Children.Clear();
            foreach (string schema in schemas.Concat(objects.Select(item => item.Schema)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var child = new ExplorerNode(schema.Length == 0 ? "(default)" : schema, ExplorerNodeKind.Schema)
                {
                    Server = Server, Schema = schema, DatabaseName = DatabaseName, IsExpanded = expanded.Contains(schema)
                };
                child.SetObjectFolders(schema, objects.Where(item => item.Schema == schema));
                Children.Add(child);
            }
        }
        NeedsLoad = false;
    }

    private void SetObjectFolders(string schema, IEnumerable<DatabaseObject> objects)
    {
        var tables = new ExplorerNode("Tables", ExplorerNodeKind.TablesFolder)
        {
            Server = Server, DatabaseName = DatabaseName, Schema = schema,
            IsExpanded = Children.FirstOrDefault(child => child.Kind == ExplorerNodeKind.TablesFolder)?.IsExpanded ?? false
        };
        var views = new ExplorerNode("Views", ExplorerNodeKind.ViewsFolder)
        {
            Server = Server, DatabaseName = DatabaseName, Schema = schema,
            IsExpanded = Children.FirstOrDefault(child => child.Kind == ExplorerNodeKind.ViewsFolder)?.IsExpanded ?? false
        };
        bool showViews = Server?.Supports(DatabaseFeatures.Views) != false;
        bool showRoutines = Server?.Supports(DatabaseFeatures.Routines) != false;
        var procedures = showRoutines ? RoutineFolder("Stored Procedures", DatabaseObjectKind.Procedure, schema) : null;
        var functions = showRoutines ? RoutineFolder("Functions", DatabaseObjectKind.Function, schema) : null;
        Children.Clear();
        Children.Add(tables);
        tables.UpdateCatalogObjects(objects);
        if (showViews)
        {
            Children.Add(views);
            views.UpdateCatalogObjects(objects);
        }
        if (procedures is not null && functions is not null)
        {
            Children.Add(procedures);
            Children.Add(functions);
        }
        NeedsLoad = false;
    }

    internal void UpdateCatalogObjects(IEnumerable<DatabaseObject> objects)
    {
        if (Kind == ExplorerNodeKind.Schema)
        {
            foreach (var folder in Children.Where(child => child.Kind is ExplorerNodeKind.TablesFolder or ExplorerNodeKind.ViewsFolder))
            {
                folder.UpdateCatalogObjects(objects);
            }
            return;
        }

        var objectKind = Kind == ExplorerNodeKind.TablesFolder ? DatabaseObjectKind.Table : DatabaseObjectKind.View;
        var nodeKind = Kind == ExplorerNodeKind.TablesFolder ? ExplorerNodeKind.Table : ExplorerNodeKind.View;
        var existing = Children.Where(child => child.Item is not null).ToDictionary(child => child.Item!);
        var nodes = objects.Where(item => item.Kind == objectKind && item.Schema == Schema)
            .Select(item => existing.GetValueOrDefault(item) ?? CreateNode(item)).ToArray();
        UpdateChildren(nodes);

        ExplorerNode CreateNode(DatabaseObject item)
        {
            var child = new ExplorerNode(item.Name, nodeKind, item) { NeedsLoad = true, Server = Server, Parent = this };
            child.Children.Add(new ExplorerNode("Loading…", ExplorerNodeKind.Placeholder));
            return child;
        }
    }

    internal void UpdateChildren(IReadOnlyList<ExplorerNode> nodes)
    {
        var wanted = nodes.ToHashSet();
        for (int index = Children.Count - 1; index >= 0; index--)
        {
            if (!wanted.Contains(Children[index]))
            {
                Children.RemoveAt(index);
            }
        }

        var retained = Children.ToHashSet();
        for (int index = 0; index < nodes.Count; index++)
        {
            var node = nodes[index];
            if (index < Children.Count && Children[index] == node)
            {
                continue;
            }
            if (retained.Contains(node))
            {
                Children.Move(Children.IndexOf(node), index);
            }
            else
            {
                Children.Insert(index, node);
            }
        }
    }

    private ExplorerNode RoutineFolder(string name, DatabaseObjectKind routineKind, string schema)
    {
        var folder = new ExplorerNode(name, ExplorerNodeKind.RoutineFolder)
        {
            Server = Server,
            DatabaseName = DatabaseName,
            Schema = schema,
            RoutineKind = routineKind,
            IsExpanded = Children.FirstOrDefault(child => child.RoutineKind == routineKind)?.IsExpanded ?? false,
            NeedsLoad = true
        };
        folder.Children.Add(new ExplorerNode("Loading…", ExplorerNodeKind.Placeholder));
        return folder;
    }

    internal void SetRoutines(IReadOnlyList<DatabaseObject> routines)
    {
        Children.Clear();
        foreach (var routine in routines)
        {
            Children.Add(new ExplorerNode(routine.Name, ExplorerNodeKind.Routine, routine) { Server = Server });
        }
        if (routines.Count == 0)
        {
            Children.Add(new ExplorerNode("None visible", ExplorerNodeKind.Placeholder));
        }
        NeedsLoad = false;
    }

    public void SetTableFolders()
    {
        Children.Clear();
        var parts = Server?.TableParts(Item?.Kind ?? DatabaseObjectKind.Table) ?? Enum.GetValues<CatalogPart>();
        foreach (var part in parts)
        {
            var folder = new ExplorerNode(part.ToString(), ExplorerNodeKind.TableFolder, Item)
            {
                TablePart = part,
                Server = Server,
                Parent = this,
                NeedsLoad = true
            };
            folder.Children.Add(new ExplorerNode("Loading…", ExplorerNodeKind.Placeholder));
            Children.Add(folder);
        }
        NeedsLoad = false;
    }

    public void SetTableMembers(IReadOnlyList<CatalogMember> members)
    {
        Children.Clear();
        foreach (var member in members)
        {
            Children.Add(new ExplorerNode(member.DisplayName, ExplorerNodeKind.TableMember, Item)
            {
                Member = member, Server = Server, Parent = this
            });
        }
        if (members.Count == 0)
        {
            Children.Add(new ExplorerNode("None", ExplorerNodeKind.Placeholder));
        }
        NeedsLoad = false;
    }
}
