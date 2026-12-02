using SqlWorkbay.Core;

namespace SqlWorkbay.Providers;

internal static class SchemaScript
{
    internal static string Header(string Database) =>
        $"-- SQL Workbay schema export from {Database.ReplaceLineEndings(" ")}\n" +
        "-- Select the destination database before running. Review permissions and references to other objects.\n\n";

    internal static (IReadOnlyList<DatabaseObject> Objects, bool HasCycle) Order(
        IEnumerable<DatabaseObject> Selected, IEnumerable<(DatabaseObject Item, DatabaseObject Dependency)> References)
    {
        var Objects = Selected.Distinct().OrderBy(Item => Item.Kind).ThenBy(Item => Item.Schema, StringComparer.Ordinal)
            .ThenBy(Item => Item.Name, StringComparer.Ordinal).ToArray();
        var Positions = Objects.Select((Item, Index) => (Item, Index)).ToDictionary(Entry => Entry.Item, Entry => Entry.Index);
        var Dependents = Objects.Select(_ => new List<int>()).ToArray();
        var Remaining = new int[Objects.Length];
        foreach (var (Item, Dependency) in References.Distinct())
        {
            if (Item != Dependency && Positions.TryGetValue(Item, out int Position) && Positions.TryGetValue(Dependency, out int Before))
            {
                Dependents[Before].Add(Position);
                Remaining[Position]++;
            }
        }

        var Ready = new PriorityQueue<int, int>();
        for (int Index = 0; Index < Objects.Length; Index++)
        {
            if (Remaining[Index] == 0)
            {
                Ready.Enqueue(Index, Index);
            }
        }
        var Ordered = new List<DatabaseObject>(Objects.Length);
        while (Ready.TryDequeue(out int Index, out _))
        {
            Ordered.Add(Objects[Index]);
            foreach (int Dependent in Dependents[Index])
            {
                if (--Remaining[Dependent] == 0)
                {
                    Ready.Enqueue(Dependent, Dependent);
                }
            }
        }
        bool HasCycle = Ordered.Count != Objects.Length;
        if (HasCycle)
        {
            Ordered.AddRange(Objects.Where((_, Index) => Remaining[Index] > 0));
        }
        return (Ordered, HasCycle);
    }

    internal const string CycleNote = "-- Some selected objects depend on each other. Review their creation order before running.\n\n";
}
