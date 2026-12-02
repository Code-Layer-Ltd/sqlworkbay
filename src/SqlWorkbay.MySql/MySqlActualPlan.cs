using System.Globalization;
using System.Text.RegularExpressions;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public static partial class MySqlActualPlan
{
    private const int OperatorLimit = 200;
    private const string Number = @"[+-]?(?:\d+(?:\.\d+)?|\.\d+)(?:[eE][+-]?\d+)?";

    public static ExecutionPlan Read(string tree)
    {
        var roots = new List<TreeNode>();
        var parents = new Stack<TreeNode>();
        using var lines = new StringReader(tree);
        int count = 0;
        bool limited = false;
        while (lines.ReadLine() is { } line)
        {
            string content = line.TrimStart();
            if (!content.StartsWith("-> ", StringComparison.Ordinal))
            {
                continue;
            }
            if (count == OperatorLimit)
            {
                limited = true;
                break;
            }

            var node = new TreeNode(line.Length - content.Length, ReadOperator(content[3..].Trim()));
            while (parents.TryPeek(out var parent) && parent.Indent >= node.Indent)
            {
                parents.Pop();
            }
            if (parents.TryPeek(out var inputTo))
            {
                inputTo.Children.Add(node);
            }
            else
            {
                roots.Add(node);
            }
            parents.Push(node);
            count++;
        }

        PlanOperator? root = roots.Count switch
        {
            0 => null,
            1 => roots[0].Build(),
            _ => new PlanOperator("Statement plans", null, null, null, null, [], roots.Select(node => node.Build()).ToArray())
        };
        return new ExecutionPlan(tree, "TREE", root, limited, IsActual: true);
    }

    internal static PlanOperator ReadOperator(string text)
    {
        PlanRuntime? runtime = null;
        var timing = ActualSuffix().Match(text);
        if (timing.Success)
        {
            runtime = timing.Groups["skipped"].Success
                ? new PlanRuntime(null, 0, null, WasSkipped: true)
                : new PlanRuntime(ReadNumber(timing, "rows"), ReadInteger(timing, "loops"),
                    ReadNumber(timing, "last"), FirstRowMilliseconds: ReadNumber(timing, "first"));
            text = text[..timing.Index].TrimEnd();
        }

        string? cost = null;
        string? rows = null;
        var estimate = EstimateSuffix().Match(text);
        if (estimate.Success)
        {
            cost = Value(estimate, "cost");
            rows = Value(estimate, "rows");
            text = text[..estimate.Index].TrimEnd();
        }

        var access = TableAccess().Match(text);
        int colon = text.IndexOf(": ", StringComparison.Ordinal);
        string name = access.Success ? access.Groups["name"].Value : colon >= 0 ? text[..colon] : text;
        string? table = Value(access, "table");
        string? index = Value(access, "index");
        return new PlanOperator(name, table, index, rows, cost, [], [], runtime, Detail: text);
    }

    private static string? Value(Match match, string group) =>
        match.Groups[group].Success ? match.Groups[group].Value : null;

    private static decimal? ReadNumber(Match match, string group) =>
        decimal.TryParse(match.Groups[group].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static long? ReadInteger(Match match, string group) =>
        long.TryParse(match.Groups[group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : null;

    [GeneratedRegex(@"(?:\(actual time=(?<first>" + Number + @")\.\.(?<last>" + Number + @") rows=(?<rows>" +
        Number + @") loops=(?<loops>\d+)\)|(?<skipped>\((?:never|not) executed\)|<(?:never|not) executed>))$",
        RegexOptions.CultureInvariant)]
    private static partial Regex ActualSuffix();

    [GeneratedRegex(@"\(cost=(?<cost>" + Number + @"(?:\.\." + Number + @")?)(?: rows=(?<rows>" + Number + @"))?\)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex EstimateSuffix();

    [GeneratedRegex(@"^(?<name>(?:.*? )?(?:scan|lookup|search)) on (?<table>\x60(?:\x60\x60|[^\x60])+\x60|[^\s]+)" +
        @"(?: using (?<index>\x60(?:\x60\x60|[^\x60])+\x60|[^\s]+))?", RegexOptions.CultureInvariant)]
    private static partial Regex TableAccess();

    private sealed record TreeNode(int Indent, PlanOperator Operator)
    {
        public List<TreeNode> Children { get; } = [];

        public PlanOperator Build() => Operator with { Children = Children.Select(child => child.Build()).ToArray() };
    }
}
