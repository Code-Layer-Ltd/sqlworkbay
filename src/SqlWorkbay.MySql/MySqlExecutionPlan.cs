using System.Text.Json;
using SqlWorkbay.Core;

namespace SqlWorkbay.MySql;

public sealed record MySqlPlanOperator(
    string Name, string? Table, string? Index, string? EstimatedRows, string? Cost,
    IReadOnlyList<KeyValuePair<string, string>> Properties, IReadOnlyList<MySqlPlanOperator> Children);

public sealed record MySqlExecutionPlan(string Json, MySqlPlanOperator? Root, bool GraphLimited)
{
    private const int GraphOperatorLimit = 200;

    public ExecutionPlan ToExecutionPlan() => new(Json, "JSON", Root is { } root ? ConvertOperator(root) : null, GraphLimited);

    private static PlanOperator ConvertOperator(MySqlPlanOperator operation)
    {
        string? description = operation.Properties.FirstOrDefault(property => property.Key == "operation").Value;
        var parsed = description is not null ? MySqlActualPlan.ReadOperator(description) : null;
        return new PlanOperator(parsed?.Name ?? operation.Name, operation.Table ?? parsed?.Table, operation.Index ?? parsed?.Index,
            operation.EstimatedRows, operation.Cost, operation.Properties, operation.Children.Select(ConvertOperator).ToArray(),
            Detail: parsed?.Detail ?? operation.Properties.FirstOrDefault(property => property.Key == "attached_condition").Value);
    }

    public static MySqlExecutionPlan FromJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 128 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new MySqlExecutionPlan(json, null, false);
            }

            var root = document.RootElement;
            string kind = "plan";
            if (root.TryGetProperty("query_block", out var block) && block.ValueKind == JsonValueKind.Object)
            {
                root = block;
                kind = "query_block";
            }
            int remaining = GraphOperatorLimit;
            bool limited = false;
            var graph = ReadOperator(root, kind, ref remaining, ref limited);
            return new MySqlExecutionPlan(json, graph, limited);
        }
        catch (JsonException)
        {
            return new MySqlExecutionPlan(json, null, false);
        }
    }

    private static MySqlPlanOperator ReadOperator(JsonElement element, string kind, ref int remaining, ref bool limited)
    {
        remaining--;
        var inputs = new List<MySqlPlanOperator>();
        var properties = new List<KeyValuePair<string, string>>();
        string? cost = Scalar(element, "estimated_total_cost");
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name == "cost_info" && property.Value.ValueKind == JsonValueKind.Object)
                {
                    cost ??= Scalar(property.Value, "query_cost") ?? Scalar(property.Value, "prefix_cost") ??
                        Scalar(property.Value, "read_cost");
                    foreach (var metric in property.Value.EnumerateObject())
                    {
                        properties.Add(new(metric.Name, DisplayValue(metric.Value)));
                    }
                }
                else if (property.Value.ValueKind == JsonValueKind.Object ||
                    property.Value.ValueKind == JsonValueKind.Array && HasOperators(property.Value))
                {
                    AddInput(property, inputs, ref remaining, ref limited);
                }
                else if (property.Value.ValueKind != JsonValueKind.Null)
                {
                    properties.Add(new(property.Name, DisplayValue(property.Value)));
                }
            }
        }
        else
        {
            foreach (var input in element.EnumerateArray())
            {
                if (input.ValueKind == JsonValueKind.Object && LimitAllowsInput(remaining, ref limited))
                {
                    string childKind = kind switch
                    {
                        "nested_loop" => "join_input",
                        "query_specifications" => "query_specification",
                        _ => "subquery"
                    };
                    inputs.Add(ReadOperator(input, childKind, ref remaining, ref limited));
                }
            }
        }

        string? operation = Scalar(element, "operation");
        string name = operation ?? kind switch
        {
            "query_block" => Scalar(element, "select_id") is { } id ? $"Query block {id}" : "Query block",
            "table" => AccessName(Scalar(element, "access_type")),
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
            _ => kind.Replace('_', ' ')
        };

        return new MySqlPlanOperator(name, Scalar(element, "table_name"), Scalar(element, "index_name") ?? Scalar(element, "key"),
            Scalar(element, "estimated_rows") ?? Scalar(element, "rows_produced_per_join") ?? Scalar(element, "rows_examined_per_scan"),
            cost, properties, inputs);
    }

    private static void AddInput(JsonProperty property, List<MySqlPlanOperator> inputs, ref int remaining, ref bool limited)
    {
        if (property.Name == "inputs" && property.Value.ValueKind == JsonValueKind.Array)
        {
            foreach (var input in property.Value.EnumerateArray())
            {
                if (input.ValueKind == JsonValueKind.Object && LimitAllowsInput(remaining, ref limited))
                {
                    inputs.Add(ReadOperator(input, "plan", ref remaining, ref limited));
                }
            }
        }
        else if (LimitAllowsInput(remaining, ref limited))
        {
            // Some MySQL operators wrap a table node without any properties of their own.
            if (property.Value.ValueKind == JsonValueKind.Object && property.Name is "join_input" or "subquery")
            {
                inputs.Add(ReadOperator(property.Value, "query_block", ref remaining, ref limited));
            }
            else
            {
                inputs.Add(ReadOperator(property.Value, property.Name, ref remaining, ref limited));
            }
        }
    }

    private static bool LimitAllowsInput(int remaining, ref bool limited)
    {
        limited |= remaining == 0;
        return remaining > 0;
    }

    private static bool HasOperators(JsonElement array) => array.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object);

    private static string? Scalar(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? DisplayValue(value) : null;

    private static string DisplayValue(JsonElement value)
    {
        string text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        return text.Length <= 2000 ? text : text[..2000] + "…";
    }

    private static string AccessName(string? access) => access switch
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
