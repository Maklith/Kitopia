using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;

namespace Kitopia.Desktop.Features.Mcp;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScenarioOperation(
    [property: Description("set_metadata, set_entries, add_input, remove_input, add_variable, remove_variable (declarations use name, not id), add_node, remove_node, set_value (port=node.binding or node.iN), connect, disconnect or arrange")]
    string Op, string? Id = null, string? Type = null, string? Name = null, string? Description = null,
    string[]? Entries = null, bool? Temporary = null, string? Port = null, JsonElement? Value = null,
    string? From = null, string? To = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScenarioStep(string Id, string Use,
    [property: Description("Data inputs only; see scenario_nodes plan.steps for references and if. Flow and layout automatic.")]
    Dictionary<string, JsonElement>? Args = null)
{
    internal const int MaxConditionDepth = 8;

    internal static ScenarioOperation[] Expand(string? name, string? entry, ScenarioStep[] steps, string? description = null)
    {
        var operations = new List<ScenarioOperation>();
        var ids = new HashSet<string>(StringComparer.Ordinal) { "entry", "start", "tick" };
        var visible = new List<string> { "start", "tick" };
        if (name != null || description != null) Add(new("set_metadata", Name: name, Description: description));
        if (entry != null) Add(new("set_entries", Entries: [entry]));
        Block(steps, ["start.flow"], 0);
        return operations.ToArray();

        void Add(ScenarioOperation operation)
        {
            if (operations.Count == 128) throw new McpException("Recipe exceeds 128 expanded operations");
            operations.Add(operation);
        }

        void Node(string id, string type, List<string> sources)
        {
            if (!ids.Add(id)) throw new McpException("DUPLICATE_STEP: " + id);
            Add(new("add_node", Id: id, Type: type));
            foreach (var source in sources) Add(new("connect", From: source, To: id + ".flow"));
        }

        void Reference(JsonElement value, string target)
        {
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (text == null || !text.StartsWith('$') || text.StartsWith("$$", StringComparison.Ordinal))
                throw new McpException("EXPECTED_REFERENCE: " + target + " requires $id or $id.port");
            var path = text[1..];
            var dot = path.IndexOf('.');
            var source = dot < 0 ? path : path[..dot];
            if (source == "entry") source = "start";
            if (!visible.Contains(source) || path.LastIndexOf('.') != dot)
                throw new McpException($"INVALID_REFERENCE: {text} is not visible at {target}. Export branch results via thenResult and elseResult.");
            Add(new("connect", From: source + (dot < 0 ? ".result" : path[dot..]), To: target));
        }

        // A block returns its open flow outputs. A subsequent step joins the selected predecessors.
        List<string> Block(ScenarioStep[] block, List<string> flow, int depth)
        {
            foreach (var step in block)
            {
                if (step == null || string.IsNullOrWhiteSpace(step.Id) || step.Id.Contains('.') || string.IsNullOrWhiteSpace(step.Use))
                    throw new McpException("INVALID_STEP: use unique ids without dots and supply use");
                var id = step.Id;
                if (step.Use == "if")
                {
                    flow = Branch(step, flow, depth);
                    continue;
                }
                Node(id, step.Use.Contains(':') ? step.Use : "plugin:kitopiaex:" + step.Use, flow);
                flow = [id + ".flow"];
                if (step.Args != null) foreach (var (key, value) in step.Args)
                {
                    if (string.IsNullOrWhiteSpace(key) || key.Contains('.') || key is "flow" or "i0")
                        throw new McpException("INVALID_STEP_ARGUMENT: args accept data inputs only");
                    var port = id + "." + key;
                    var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    if (text?.StartsWith("$$", StringComparison.Ordinal) == true)
                        Add(new("set_value", Port: port, Value: JsonSerializer.SerializeToElement(text[1..])));
                    else if (text?.StartsWith('$') == true) Reference(value, port);
                    else Add(new("set_value", Port: port, Value: value));
                }
                visible.Add(id);
            }
            return flow;
        }

        List<string> Branch(ScenarioStep step, List<string> sources, int depth)
        {
            if (depth >= MaxConditionDepth) throw new McpException($"INVALID_STEP: at most {MaxConditionDepth} nested conditions");
            var id = step.Id;
            var args = step.Args;
            if (args == null || args.ContainsKey("value") == args.ContainsKey("condition") ||
                args.Keys.Any(k => k is not ("value" or "condition" or "then" or "else" or "type" or "thenResult" or "elseResult")))
                throw new McpException("INVALID_IF: use either value or condition, then/else arrays and optional type + thenResult + elseResult");
            var export = args.ContainsKey("type");
            if (export != args.ContainsKey("thenResult") || export != args.ContainsKey("elseResult") ||
                export && args["type"].ValueKind != JsonValueKind.String)
                throw new McpException("INVALID_IF: supply type, thenResult and elseResult together");
            var test = export ? id + "_if" : id;
            if (args.TryGetValue("condition", out var predicate))
            {
                if (predicate.ValueKind != JsonValueKind.Object || predicate.EnumerateObject().Count() != 1 ||
                    !predicate.TryGetProperty("notEmpty", out var list))
                    throw new McpException("INVALID_IF: expected condition:{notEmpty:$list}");
                // Keep generated intermediates out of the recipe scope. int32 widens to double on connection.
                var count = id + "_count";
                var compare = id + "_compare";
                Node(count, "plugin:kitopiaex:list.count", sources);
                Reference(list, count + ".items");
                Node(compare, "plugin:kitopiaex:math.compare", [count + ".flow"]);
                Add(new("connect", From: count + ".result", To: compare + ".left"));
                Add(new("set_value", Port: compare + ".operation", Value: JsonSerializer.SerializeToElement(">")));
                Add(new("set_value", Port: compare + ".right", Value: JsonSerializer.SerializeToElement(0)));
                Node(test, "builtin:Condition", [compare + ".flow"]);
                Add(new("connect", From: compare + ".result", To: test + ".value"));
            }
            else
            {
                Node(test, "builtin:Condition", sources);
                Reference(args["value"], test + ".value");
            }
            if (export) Add(new("add_variable", Name: id, Type: args["type"].GetString()));
            var flow = new List<string>();
            foreach (var arm in new[] { "then", "else" })
            {
                var mark = visible.Count;
                if (args.ContainsKey("condition")) visible.Add(id + "_count");
                List<string> exits = [test + (arm == "then" ? ".o0" : ".o1")];
                if (args.TryGetValue(arm, out var body))
                {
                    ScenarioStep[]? children;
                    try { children = body.Deserialize<ScenarioStep[]>(JsonSerializerOptions.Web); }
                    catch (JsonException) { throw new McpException($"INVALID_IF: {id}.{arm} must be a step array"); }
                    exits = Block(children ?? throw new McpException("INVALID_IF: null branch"), exits, depth + 1);
                }
                if (export)
                {
                    var setter = id + "_" + arm;
                    Node(setter, "VariableSet:" + id, exits);
                    Reference(args[arm + "Result"], setter + ".value");
                    flow.Add(setter + ".flow");
                }
                else flow.AddRange(exits);
                visible.RemoveRange(mark, visible.Count - mark);
            }
            if (!export) return flow;
            Node(id, "VariableGet:" + id, flow);
            visible.Add(id);
            return [id + ".flow"];
        }
    }
}
