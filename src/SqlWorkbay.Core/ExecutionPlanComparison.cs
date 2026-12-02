using System.Globalization;

namespace SqlWorkbay.Core;

public enum PlanChange { Unchanged, Changed, RuntimeChanged, Added, Removed }

public sealed record PlanLocation(PlanOperator Operator, string Path, int Depth);

public sealed record PlanDifference(PlanLocation? Before, PlanLocation? After, PlanChange Change, string Description);

public static class ExecutionPlanComparison
{
    public static IReadOnlyList<PlanDifference> Compare(ExecutionPlan before, ExecutionPlan after)
    {
        bool differentFormats = before.Format != after.Format;
        var left = Flatten(before.Root, differentFormats);
        var right = Flatten(after.Root, differentFormats);
        var pairs = new Dictionary<string, PlanLocation>(StringComparer.Ordinal);
        var available = right.ToList();

        Match((first, second) => first.Path == second.Path && SameOperator(first, second));
        Match(SameOperator);
        Match((first, second) => first.Path == second.Path &&
            Identifier(first.Operator.Table) == Identifier(second.Operator.Table));

        var differences = left.Select(item => pairs.TryGetValue(item.Path, out var match)
            ? Difference(item, match, differentFormats, before.IsActual && after.IsActual)
            : new PlanDifference(item, null, PlanChange.Removed, "Only in the baseline")).ToList();
        differences.AddRange(available.Select(item => new PlanDifference(null, item, PlanChange.Added, "Only in the comparison")));
        return differences;

        bool SameOperator(PlanLocation first, PlanLocation second) =>
            Name(first.Operator.Name, differentFormats).Equals(Name(second.Operator.Name, differentFormats), StringComparison.OrdinalIgnoreCase) &&
            Identifier(first.Operator.Table) == Identifier(second.Operator.Table) &&
            Identifier(first.Operator.Index) == Identifier(second.Operator.Index);

        void Match(Func<PlanLocation, PlanLocation, bool> matches)
        {
            foreach (var item in left.Where(item => !pairs.ContainsKey(item.Path)))
            {
                int index = available.FindIndex(candidate => matches(item, candidate));
                if (index >= 0)
                {
                    pairs.Add(item.Path, available[index]);
                    available.RemoveAt(index);
                }
            }
        }
    }

    private static IReadOnlyList<PlanLocation> Flatten(PlanOperator? root, bool differentFormats)
    {
        var locations = new List<PlanLocation>();
        if (root is not null)
        {
            Add([root], "", 0);
        }
        return locations;

        void Add(IEnumerable<PlanOperator> siblings, string parent, int depth)
        {
            int position = 0;
            foreach (var operation in siblings.SelectMany(Expand))
            {
                position++;
                string path = parent.Length == 0 ? position.ToString(CultureInfo.InvariantCulture) : $"{parent}.{position}";
                locations.Add(new PlanLocation(operation, path, depth));
                Add(operation.Children, path, depth + 1);
            }
        }

        IEnumerable<PlanOperator> Expand(PlanOperator operation) =>
            operation.Children.Count > 0 && (operation.Name == "Statement plans" ||
                differentFormats && (operation.Name.StartsWith("Query block", StringComparison.Ordinal) ||
                    operation.Name is "Join inputs" or "Join input" or "Query input" or "Query inputs"))
                ? operation.Children.SelectMany(Expand)
                : [operation];
    }

    private static PlanDifference Difference(PlanLocation first, PlanLocation second, bool differentFormats, bool compareRuntime)
    {
        var left = first.Operator;
        var right = second.Operator;
        var changes = new List<string>();
        if (!Name(left.Name, differentFormats).Equals(Name(right.Name, differentFormats), StringComparison.OrdinalIgnoreCase))
        {
            changes.Add("Operator");
        }
        if (Identifier(left.Table) != Identifier(right.Table) || Identifier(left.Index) != Identifier(right.Index) ||
            Property(left, "Schema") != Property(right, "Schema") || Property(left, "Database") != Property(right, "Database"))
        {
            changes.Add("Source or index");
        }
        if (first.Path != second.Path)
        {
            changes.Add("Position");
        }
        if (!SameNumber(left.EstimatedRows, right.EstimatedRows))
        {
            changes.Add("Estimated rows");
        }
        if (!SameNumber(left.Cost, right.Cost))
        {
            changes.Add("Cost");
        }
        if (!differentFormats && (left.Detail != right.Detail ||
            Property(left, "LogicalOp") != Property(right, "LogicalOp") || Property(left, "Parallel") != Property(right, "Parallel")))
        {
            changes.Add("Operator details");
        }

        bool runtimeChanged = compareRuntime && left.Runtime != right.Runtime;
        var change = changes.Count > 0 ? PlanChange.Changed : runtimeChanged ? PlanChange.RuntimeChanged : PlanChange.Unchanged;
        if (runtimeChanged)
        {
            changes.Add("Runtime metrics");
        }
        return new PlanDifference(first, second, change, string.Join(", ", changes));
    }

    private static string? Property(PlanOperator operation, string name) =>
        operation.Properties.FirstOrDefault(property => property.Key == name).Value;

    private static string Name(string name, bool differentFormats)
    {
        if (!differentFormats)
        {
            return name;
        }
        if (name.StartsWith("Covering ", StringComparison.OrdinalIgnoreCase))
        {
            name = name[9..];
        }
        return name switch
        {
            "Single-row index lookup" => "Index lookup",
            "Single row lookup" => "Index lookup",
            _ => name
        };
    }

    private static string? Identifier(string? name) => name is { Length: >= 2 } && name[0] == '`' && name[^1] == '`'
        ? name[1..^1].Replace("``", "`", StringComparison.Ordinal) : name;

    private static bool SameNumber(string? first, string? second) => first == second ||
        decimal.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var left) &&
        decimal.TryParse(second, NumberStyles.Float, CultureInfo.InvariantCulture, out var right) && left == right;
}
