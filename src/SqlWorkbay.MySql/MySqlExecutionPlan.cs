using System.Text.Json;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed record MySqlPlanOperator(
    string Name, string? Table, string? Index, string? EstimatedRows, string? Cost,
    IReadOnlyList<KeyValuePair<string, string>> Properties, IReadOnlyList<MySqlPlanOperator> Children)
{
    internal PlanRuntime? Runtime { get; init; }
}

internal sealed record MySqlPlanMetrics(string EstimatedRowField, Func<JsonElement, PlanRuntime?>? ReadRuntime);

public sealed record MySqlExecutionPlan(string Json, MySqlPlanOperator? Root, bool GraphLimited)
{
    private const int GraphOperatorLimit = 200;

    public ExecutionPlan ToExecutionPlan() => new(Json, "JSON", Root is { } RootValue ? ConvertOperator(RootValue) : null, GraphLimited);

    private static PlanOperator ConvertOperator(MySqlPlanOperator Operation)
    {
        string? Description = Operation.Properties.FirstOrDefault(Property => Property.Key == "operation").Value;
        var Parsed = Description is not null ? MySqlActualPlan.ReadOperator(Description) : null;
        string Name = Parsed?.Name ?? Operation.Name;
        string? Table = Operation.Table ?? Parsed?.Table;
        string? Index = Operation.Index ?? Parsed?.Index;
        var Grouping = Name == "Statement plans" ? PlanGrouping.Always :
            Name.StartsWith("Query block", StringComparison.Ordinal) ||
            Name is "Join inputs" or "Join input" or "Query input" or "Query inputs" ? PlanGrouping.AcrossFormats : PlanGrouping.None;
        return new PlanOperator(Name, Table, Index, Operation.EstimatedRows, Operation.Cost, Operation.Properties,
            Operation.Children.Select(ConvertOperator).ToArray(), Runtime: Operation.Runtime,
            Detail: Parsed?.Detail ?? Operation.Properties.FirstOrDefault(Property => Property.Key == "attached_condition").Value)
        {
            Comparison = MySqlActualPlan.ComparisonFor(Name, Table, Index, Grouping)
        };
    }

    public static MySqlExecutionPlan FromJson(string Json) => FromJson(Json, Metrics: null);

    internal static MySqlExecutionPlan FromJson(string Json, MySqlPlanMetrics? Metrics)
    {
        try
        {
            using var Document = JsonDocument.Parse(Json, new JsonDocumentOptions { MaxDepth = 128 });
            if (Document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new MySqlExecutionPlan(Json, null, false);
            }

            var Root = Document.RootElement;
            string Kind = "plan";
            if (Root.TryGetProperty("query_block", out var Block) && Block.ValueKind == JsonValueKind.Object)
            {
                Root = Block;
                Kind = "query_block";
            }
            int Remaining = GraphOperatorLimit;
            bool Limited = false;
            var Graph = ReadOperator(Root, Kind, ref Remaining, ref Limited, Metrics);
            return new MySqlExecutionPlan(Json, Graph, Limited);
        }
        catch (JsonException)
        {
            return new MySqlExecutionPlan(Json, null, false);
        }
    }

    private static MySqlPlanOperator ReadOperator(JsonElement Element, string Kind, ref int Remaining, ref bool Limited, MySqlPlanMetrics? Metrics)
    {
        Remaining--;
        var Inputs = new List<MySqlPlanOperator>();
        var Properties = new List<KeyValuePair<string, string>>();
        string? Cost = Scalar(Element, "estimated_total_cost");
        if (Element.ValueKind == JsonValueKind.Object)
        {
            foreach (var Property in Element.EnumerateObject())
            {
                if (Property.Name == "cost_info" && Property.Value.ValueKind == JsonValueKind.Object)
                {
                    Cost ??= Scalar(Property.Value, "query_cost") ?? Scalar(Property.Value, "prefix_cost") ??
                        Scalar(Property.Value, "read_cost");
                    foreach (var Metric in Property.Value.EnumerateObject())
                    {
                        Properties.Add(new(Metric.Name, DisplayValue(Metric.Value)));
                    }
                }
                else if (Property.Value.ValueKind == JsonValueKind.Object ||
                    (Property.Value.ValueKind == JsonValueKind.Array && HasOperators(Property.Value)))
                {
                    AddInput(Property, Inputs, ref Remaining, ref Limited, Metrics);
                }
                else if (Property.Value.ValueKind != JsonValueKind.Null)
                {
                    Properties.Add(new(Property.Name, DisplayValue(Property.Value)));
                }
            }
        }
        else
        {
            foreach (var Input in Element.EnumerateArray())
            {
                if (Input.ValueKind == JsonValueKind.Object && LimitAllowsInput(Remaining, ref Limited))
                {
                    string ChildKind = Kind switch
                    {
                        "nested_loop" => "join_input",
                        "query_specifications" => "query_specification",
                        _ => "subquery"
                    };
                    Inputs.Add(ReadOperator(Input, ChildKind, ref Remaining, ref Limited, Metrics));
                }
            }
        }

        string? Operation = Scalar(Element, "operation");
        string Name = Operation ?? Kind switch
        {
            "query_block" => Scalar(Element, "select_id") is { } Id ? $"Query block {Id}" : "Query block",
            "table" => AccessName(Scalar(Element, "access_type")),
            "nested_loop" => "Join inputs",
            "join_input" => "Join input",
            "ordering_operation" => "Sort",
            "grouping_operation" => "Group",
            "windowing" => "Window functions",
            "duplicates_removal" => "Remove duplicates",
            "materialized_from_subquery" => "Materialize subquery",
            "union_result" => "Union",
            "query_specifications" => "Query inputs",
            "query_specification" => "Query input",
            "buffer_result" => "Buffer results",
            "plan" => "Execution plan",
            _ => Kind.Replace('_', ' ')
        };

        return new MySqlPlanOperator(Name, Scalar(Element, "table_name"), Scalar(Element, "index_name") ?? Scalar(Element, "key"),
            Scalar(Element, "estimated_rows") ?? Scalar(Element, "rows_produced_per_join") ?? Scalar(Element, "rows_examined_per_scan") ??
                (Metrics is null ? null : Scalar(Element, Metrics.EstimatedRowField)),
            Cost, Properties, Inputs)
        {
            Runtime = Metrics?.ReadRuntime?.Invoke(Element)
        };
    }

    private static void AddInput(JsonProperty Property, List<MySqlPlanOperator> Inputs, ref int Remaining, ref bool Limited, MySqlPlanMetrics? Metrics)
    {
        if (Property.Name == "inputs" && Property.Value.ValueKind == JsonValueKind.Array)
        {
            foreach (var Input in Property.Value.EnumerateArray())
            {
                if (Input.ValueKind == JsonValueKind.Object && LimitAllowsInput(Remaining, ref Limited))
                {
                    Inputs.Add(ReadOperator(Input, "plan", ref Remaining, ref Limited, Metrics));
                }
            }
        }
        else if (LimitAllowsInput(Remaining, ref Limited))
        {
            // Some MySQL operators wrap a table node without any properties of their own.
            if (Property.Value.ValueKind == JsonValueKind.Object && Property.Name is "join_input" or "subquery")
            {
                Inputs.Add(ReadOperator(Property.Value, "query_block", ref Remaining, ref Limited, Metrics));
            }
            else
            {
                Inputs.Add(ReadOperator(Property.Value, Property.Name, ref Remaining, ref Limited, Metrics));
            }
        }
    }

    private static bool LimitAllowsInput(int Remaining, ref bool Limited)
    {
        Limited |= Remaining == 0;
        return Remaining > 0;
    }

    private static bool HasOperators(JsonElement Array) => Array.EnumerateArray().Any(Item => Item.ValueKind == JsonValueKind.Object);

    private static string? Scalar(JsonElement Element, string Name) =>
        Element.ValueKind == JsonValueKind.Object && Element.TryGetProperty(Name, out var Value) &&
        Value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? DisplayValue(Value) : null;

    private static string DisplayValue(JsonElement Value)
    {
        string Text = Value.ValueKind == JsonValueKind.String ? Value.GetString()! : Value.GetRawText();
        return Text.Length <= 2000 ? Text : Text[..2000] + "…";
    }

    private static string AccessName(string? Access) => Access switch
    {
        "ALL" => "Table scan",
        "index" => "Index scan",
        "range" => "Index range scan",
        "ref" or "ref_or_null" or "eq_ref" => "Index lookup",
        "const" or "system" => "Single row lookup",
        "index_merge" => "Index merge",
        _ => "Table access"
    };
}
