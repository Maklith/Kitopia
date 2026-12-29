using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Avalonia;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.SearchWindow.InputData;
using Editor = Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor.TaskEditorViewModel;

namespace Kitopia.Desktop.Features.CustomScenario;

public static class ScenarioGraphEditing
{
    internal static CustomScenario Create()
    {
        var graph = new CustomScenario { ActionSurfaces = ActionSurface.Home | ActionSurface.Scenario };
        AddRoot("lang.kitopia.nodes.start", 0);
        AddRoot("lang.kitopia.nodes.repeat", 230);
        return graph;

        void AddRoot(string title, double y)
        {
            var node = new ScenarioMethodNode
            {
                Title = title, Location = new Point(0, y),
                ScenarioMethod = new ScenarioMethod(ScenarioMethodType.Default)
            };
            node.Output.Add(new ConnectorItem
            {
                Source = node, ConnectorType = ConnectorType.Output, Title = "lang.kitopia.start",
                InputObject = new CustomScenarioValue(typeof(NodeConnectorClass), null)
            });
            graph.Nodes.Add(node);
        }
    }

    internal static Size EstimateSize(ScenarioNodeBase node) => node is ScenarioMethodNode method
        ? new Size(method.ScenarioMethod?.Type is ScenarioMethodType.PluginMethod or ScenarioMethodType.Action ? 672 : 448,
            108 + 48 * Math.Max(method.Input.Count, method.Output.Count)) : new Size(40, 40);

    internal static string? Binding(ConnectorItem port)
    {
        if (port.BindingName is { Length: > 0 } name) return name;
        var type = port.InputObject.SerializeType;
        if (port.EntrySource != null && type == typeof(string)) return "directory";
        if (port.Source is not ScenarioMethodNode node) return null;
        // A picker kept its original scalar result and appended a separate confirmation flag.
        if (port.ConnectorType == ConnectorType.Output && ScenarioNodePresentation.Key(node) is
            "interaction.pick-file" or "interaction.pick-files" or "interaction.pick-save-path" or "interaction.pick-folder")
        {
            if (port.AutoUnboxPropertyName is "Path" or "Paths") return "result";
            if (port.AutoUnboxPropertyName == "Confirmed") return "confirmed";
        }
        var ports = port.ConnectorType == ConnectorType.Output ? node.Output : node.Input;
        var flow = type == typeof(NodeConnectorClass);
        if (ports.Count(p => (p.InputObject.SerializeType == typeof(NodeConnectorClass)) == flow) != 1) return null;
        return flow ? "flow" : port.ConnectorType == ConnectorType.Output ? "result" : "value";
    }

    // The caller owns the isolated draft and discards the whole batch on failure.
    public static bool Apply(CustomScenario graph, Dictionary<string, ScenarioNodeBase> nodes, JsonElement operations,
        Func<string, ScenarioMethodNode> createNode, bool preserveLayout = false)
    {
        if (operations.ValueKind != JsonValueKind.Array) throw new ArgumentException("Expected an operations array.");
        if (graph.Nodes.Count < 2 || graph.Nodes[0] is not ScenarioMethodNode || graph.Nodes[1] is not ScenarioMethodNode)
            throw new InvalidOperationException("The graph requires start and tick nodes.");

        ScenarioNodeBase Node(string id) => nodes.TryGetValue(id, out var node) && graph.Nodes.Contains(node)
            ? node : throw new ArgumentException("Unknown draft node id.");

        ConnectorItem Port(string key, char direction)
        {
            var dot = key.LastIndexOf('.');
            if (dot <= 0 || dot + 1 >= key.Length || Node(key[..dot]) is not ScenarioMethodNode node)
                throw new ArgumentException($"Expected node.{direction}N or node.binding.");
            var ports = direction == 'i' ? node.Input : node.Output;
            var name = key[(dot + 1)..];
            if (name[0] != direction || !int.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
            {
                var matches = ports.Where(p => Binding(p) == name).Take(2).ToArray();
                if (matches.Length != 1) throw new ArgumentException("Unknown or ambiguous port binding. Use its numbered port.");
                return matches[0];
            }
            if (name.Length > 2 && name[1] == '0' || index >= ports.Count || ports[index].Source != node ||
                ports[index].ConnectorType != (direction == 'i' ? ConnectorType.Input : ConnectorType.Output))
                throw new ArgumentException("Invalid port index or direction.");
            return ports[index];
        }

        var arrange = false;
        var operationIndex = 0;
        var right = 0d;
        foreach (var operation in operations.EnumerateArray())
        {
            try { ApplyOne(operation); }
            catch (ArgumentException error)
            {
                error.Data["operationIndex"] = operationIndex;
                throw;
            }
            operationIndex++;
        }
        if (arrange) Editor.ArrangeNodes(graph, graph.Nodes.ToDictionary(node => node, EstimateSize));
        return arrange;

        void ApplyOne(JsonElement operation)
        {
            var op = Text(operation, "op");
            if (!preserveLayout && op is "add_node" or "connect" or "set_entries" or "add_input")
                arrange = true;
            switch (op)
            {
                case "set_metadata":
                    var hasName = operation.TryGetProperty("name", out _);
                    var hasDescription = operation.TryGetProperty("description", out var description);
                    if (!hasName && !hasDescription || hasDescription && description.ValueKind != JsonValueKind.String)
                        throw new ArgumentException("Expected name or description as text.");
                    if (hasName) graph.Name = Text(operation, "name");
                    if (hasDescription) graph.Description = description.GetString()!;
                    break;
                case "set_entries":
                    if (!operation.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
                        throw new ArgumentException("Expected an entries array.");
                    var selected = ActionSurface.None;
                    foreach (var item in entries.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String ||
                            !Enum.TryParse<ActionSurface>(item.GetString(), true, out var surface) ||
                            surface == ActionSurface.None || !Enum.IsDefined(surface) || (selected & surface) != 0 ||
                            !surface.ToString().Equals(item.GetString(), StringComparison.OrdinalIgnoreCase))
                            throw new ArgumentException("Expected unique entry names.");
                        selected |= surface;
                    }
                    UpdateEntries(graph, selected, true);
                    break;
                case "add_input":
                case "remove_input":
                case "add_variable":
                case "remove_variable":
                    EditDeclaration(graph, operation, op);
                    break;
                case "add_node":
                {
                    var id = Text(operation, "id");
                    if (nodes.ContainsKey(id) || id is "start" or "tick")
                        throw new ArgumentException("Duplicate or reserved node id.");
                    var node = createNode(Text(operation, "type"));
                    if (node == null || graph.Nodes.Contains(node)) throw new ArgumentException("Invalid node type.");
                    if (preserveLayout && !arrange)
                    {
                        if (right == 0) right = graph.Nodes.Max(n => n.Location.X + EstimateSize(n).Width) + 96;
                        node.Location = new Point(right, 32);
                        right += EstimateSize(node).Width + 96;
                    }
                    graph.Nodes.Add(node);
                    nodes.Add(id, node);
                    break;
                }
                case "remove_node":
                {
                    var id = Text(operation, "id");
                    if (!Editor.RemoveNode(graph, Node(id))) throw new ArgumentException("Cannot remove start or tick.");
                    nodes.Remove(id);
                    break;
                }
                case "set_value":
                {
                    var port = Port(Text(operation, "port"), 'i');
                    if (!port.InputObject.IsSelf || port.IsConnected || !operation.TryGetProperty("value", out var value))
                        throw new ArgumentException("Expected a value for an editable, disconnected input.");
                    var node = (ScenarioMethodNode)port.Source;
                    if (node.ScenarioMethod is null) throw new ArgumentException("Invalid node type.");
                    var literal = Literal(port.InputObject.SerializeType, value);
                    // Binding another saved scenario would reveal its input definitions without read approval.
                    if (node.ScenarioMethod.HasLocalItemInputs && node.Input.IndexOf(port) == 1 &&
                        literal is string key && key.StartsWith("CustomScenario:", StringComparison.Ordinal))
                        throw new ArgumentException("Bind nested scenarios in the local editor.");
                    if (node.ScenarioMethod.HasPortCount && port == node.Input[1])
                    {
                        if (literal is not int count || count is < 1 or > 10)
                            throw new ArgumentException("Output count must be between 1 and 10.");
                        Editor.ResizeOutputs(graph, node, count);
                        if (!preserveLayout) arrange = true;
                    }
                    port.InputObject.Value = literal;
                    if (node.ScenarioMethod.HasLocalItemInputs && node.Input.IndexOf(port) == 1)
                        Editor.SynchronizeLocalItemInputs(graph, node);
                    break;
                }
                case "connect":
                case "disconnect":
                    var source = Port(Text(operation, "from"), 'o');
                    var target = Port(Text(operation, "to"), 'i');
                    if (op == "connect")
                    {
                        if (!Editor.TryConnect(graph, source, target, null))
                        {
                            var code = source.Source == target.Source ? "CYCLE" : target.OnlySelfInput ? "LITERAL_ONLY" :
                                !ScenarioGraph.CanConnect(source, target) ? "TYPE_MISMATCH" :
                                graph.Connections.Any(edge => edge.Source == source && edge.Target == target) ? "DUPLICATE_CONNECTION" : "CYCLE";
                            throw new ArgumentException(code)
                            {
                                Data = { ["code"] = code, ["actual"] = source.InputObject.SerializeType.Name,
                                    ["expected"] = target.InputObject.SerializeType.Name }
                            };
                        }
                    }
                    else
                    {
                        var edge = graph.Connections.FirstOrDefault(e => e.Source == source && e.Target == target)
                            ?? throw new ArgumentException("Connection not found.");
                        Editor.RemoveConnection(graph, edge);
                    }
                    break;
                case "arrange":
                    arrange = true;
                    break;
                default:
                    throw new ArgumentException("Unknown graph operation.");
            }
        }
    }

    private static string Text(JsonElement operation, string key)
    {
        if (operation.ValueKind == JsonValueKind.Object && operation.TryGetProperty(key, out var item) &&
            item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            return item.GetString()!;
        throw new ArgumentException($"Expected nonempty text for {key}.");
    }

    private static void EditDeclaration(CustomScenario graph, JsonElement operation, string op)
    {
        var name = Text(operation, "name");
        var input = op is "add_input" or "remove_input";
        var temporary = !input && operation.TryGetProperty("temporary", out var temp) && temp.GetBoolean();
        var declarations = input ? graph.InputValue : temporary ? graph.TempValue : graph.Values;
        if (op is "add_input" or "add_variable")
        {
            if (declarations.ContainsKey(name)) throw new ArgumentException("Duplicate declaration name.");
            var type = temporary && !operation.TryGetProperty("type", out _) ? typeof(object) :
                Text(operation, "type").ToLowerInvariant() switch
                {
                    "string" => typeof(string),
                    "bool" or "boolean" => typeof(bool),
                    "int" or "int32" => typeof(int),
                    "bigint" or "biginteger" when !input => typeof(BigInteger),
                    "double" => typeof(double),
                    "string[]" => typeof(string[]),
                    "files" => typeof(IReadOnlyList<string>),
                    "capture" when input => typeof(ScreenCaptureResult),
                    "window" when input => typeof(nint),
                    "inputs" when input => typeof(InputData[]),
                    _ => throw new ArgumentException("Unsupported declaration type.")
                };
            object? initial = !input && !temporary && type == typeof(BigInteger) ? BigInteger.Zero : null;
            if (operation.TryGetProperty("value", out var value))
            {
                if (input || temporary) throw new ArgumentException("Only stored variables accept initial values.");
                initial = Literal(type, value);
            }
            declarations.Add(name, new CustomScenarioValue(type, initial));
        }
        else if (input && graph.AutoCreatedInputNames.Contains(name) || !declarations.Remove(name))
            throw new ArgumentException("Unknown declaration or automatic input. Change entries to remove automatic inputs.");

        if (input)
        {
            graph.IsHaveInputValue = graph.InputValue.Count != 0;
            UpdateEntries(graph, (graph.ActionSurfaces ?? CustomScenario.DefaultActionSurfaces) & graph.CompatibleActionSurfaces, false);
        }
    }

    private static void UpdateEntries(CustomScenario graph, ActionSurface selected, bool addMissing)
    {
        var entries = Enum.GetValues<ActionSurface>().Where(surface => (selected & surface) != 0);
        Editor.RemoveUnusedAutoCreatedInputs(entries, graph.InputValue, graph.AutoCreatedInputNames);
        if (addMissing)
            foreach (var entry in entries) Editor.AddEntryInputs(entry, graph.InputValue, graph.AutoCreatedInputNames);
        graph.IsHaveInputValue = graph.InputValue.Count != 0;
        if ((selected & graph.CompatibleActionSurfaces) != selected)
            throw new ArgumentException("Selected entries cannot supply all required inputs.");
        graph.ActionSurfaces = selected;
        Editor.SynchronizeEntryPorts(graph, graph.InputValue, graph.AutoCreatedInputNames);
    }

    internal static object Literal(Type type, JsonElement value)
    {
        if (type == typeof(string) && value.ValueKind == JsonValueKind.String) return value.GetString()!;
        if (type == typeof(bool) && value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean();
        if (type == typeof(BigInteger) && value.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
            BigInteger.TryParse(value.ToString(), CultureInfo.InvariantCulture, out var bigInteger)) return bigInteger;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (type == typeof(int) && value.TryGetInt32(out var integer)) return integer;
            if (type == typeof(double) && value.TryGetDouble(out var number) && double.IsFinite(number)) return number;
        }
        if ((type == typeof(string[]) || type == typeof(IReadOnlyList<string>)) && value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String
                ? item.GetString()! : throw new ArgumentException("Expected an array of strings.")).ToArray();
        if (type.IsEnum && value.ValueKind == JsonValueKind.String && Enum.IsDefined(type, value.GetString()!))
            return Enum.Parse(type, value.GetString()!);
        throw new ArgumentException("Unsupported or mismatched input value.");
    }

    public static IReadOnlyList<object> Validate(CustomScenario graph) => Validate(graph, graph.AutoTriggers);

    internal static IReadOnlyList<object> Validate(CustomScenario graph, IEnumerable<string> triggers)
    {
        ScenarioGraph.InferTypes(graph);
        var errors = new List<object>();
        foreach (var trigger in triggers)
            if (!CustomScenarioGlobe.IsValidTrigger(trigger))
                errors.Add(new
                {
                    code = ScenarioSchedule.IsReserved(trigger) ? "invalid_schedule" :
                        ScenarioExternalTrigger.IsReserved(trigger) ? "invalid_external_trigger" : "missing_trigger",
                    trigger
                });

        for (var i = 0; i < 2; i++)
            if (graph.Nodes.ElementAtOrDefault(i) is not ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Default,
                    Input.Count: 0, Output.Count: > 0 } root || root.Output[0].InputObject.SerializeType != typeof(NodeConnectorClass))
                errors.Add(new { code = "invalid_root", nodeIndex = i, expected = i == 0 ? "start" : "tick" });

        var schedulesNeedInputs = graph.SchedulesEnabled && graph.InputValue.Count > 0 && triggers.Any(ScenarioSchedule.IsReserved);
        var externalTriggersNeedInputs = graph.InputValue.Count > 0 && triggers.Any(ScenarioExternalTrigger.IsReserved);
        if (schedulesNeedInputs || externalTriggersNeedInputs)
            errors.Add(new { code = schedulesNeedInputs ? "schedule_requires_no_inputs" : "external_trigger_requires_no_inputs" });
        if (graph.IsHaveInputValue != (graph.InputValue.Count > 0)) errors.Add(new { code = "input_flag_mismatch" });
        if (graph.ActionSurfaces is { } entries && (entries & ~graph.CompatibleActionSurfaces) != 0)
            errors.Add(new { code = "incompatible_entries", entries = (entries & ~graph.CompatibleActionSurfaces).ToString() });

        var ports = new HashSet<ConnectorItem>();
        var targets = new Dictionary<ConnectorItem, ConnectorItem>();
        var flowSources = new HashSet<ConnectorItem>();
        for (var i = 0; i < graph.Nodes.Count; i++)
        {
            if (graph.Nodes[i] is KnotNodeViewModel { Connector: { } connector }) ports.Add(connector);
            else if (graph.Nodes[i] is ScenarioMethodNode node)
            {
                ports.UnionWith(node.Input);
                ports.UnionWith(node.Output);
                var method = node.ScenarioMethod;
                if (method == null)
                {
                    errors.Add(new { code = "missing_method", nodeIndex = i });
                    continue;
                }
                var declarations = method.Type switch
                {
                    ScenarioMethodType.VariableGet or ScenarioMethodType.VariableSet => graph.Values,
                    ScenarioMethodType.TempVariableGet or ScenarioMethodType.TempVariableSet => graph.TempValue,
                    ScenarioMethodType.InputVariableGet => graph.InputValue,
                    _ => null
                };
                if (declarations != null)
                {
                    if (method.ValueName == null || !declarations.TryGetValue(method.ValueName, out var value))
                        errors.Add(new { code = "missing_declaration", nodeIndex = i, name = method.ValueName });
                    else if (method.Type == ScenarioMethodType.VariableSet &&
                             node.Input.ElementAtOrDefault(1)?.InputObject.SerializeType != value.SerializeType ||
                             method.Type is ScenarioMethodType.VariableGet or ScenarioMethodType.InputVariableGet &&
                             node.Output.ElementAtOrDefault(1)?.InputObject.SerializeType != value.SerializeType)
                        errors.Add(new { code = "changed_declaration_type", nodeIndex = i, name = method.ValueName });
                }
                if (node.ProgrammingInputError() is { } error)
                    errors.Add(new { code = error == "invalidSchema" ? "invalid_schema" : "invalid_expression", nodeIndex = i });
                if (method.Type == ScenarioMethodType.PluginMethod && method.Method == null)
                    errors.Add(new { code = "missing_method", nodeIndex = i });
            }
            else errors.Add(new { code = "unknown_node", nodeIndex = i });
        }
        for (var i = 0; i < graph.Connections.Count; i++)
        {
            var edge = graph.Connections[i];
            if (!ports.Contains(edge.Source) || !ports.Contains(edge.Target))
                errors.Add(new { code = "dangling_connection", connectionIndex = i });
            else if (edge.Source.ConnectorType == ConnectorType.Input || edge.Target.ConnectorType == ConnectorType.Output ||
                     !ScenarioGraph.CanConnect(edge.Source, edge.Target))
                errors.Add(new { code = "incompatible_connection", connectionIndex = i });
            else if (edge.Source.InputObject.SerializeType == typeof(NodeConnectorClass)
                         ? !flowSources.Add(edge.Source) : !targets.TryAdd(edge.Target, edge.Source))
                errors.Add(new { code = "multiple_connections", connectionIndex = i });
        }
        if (ScenarioGraph.HasCycle(graph.Connections)) errors.Add(new { code = "cycle" });
        else if (graph.GetIterationOwners() == null) errors.Add(new { code = "invalid_iteration_scope" });
        else if (graph.Nodes.Count >= 2 && graph.Functions() == null) errors.Add(new { code = "invalid_function_scope" });
        for (var i = 0; i < graph.Nodes.Count; i++)
        {
            if (graph.Nodes[i] is ScenarioMethodNode node)
                for (var j = 0; j < node.Input.Count; j++)
                {
                    var input = node.Input[j];
                    var source = targets.GetValueOrDefault(input);
                    if (!input.IsMissingInput(source, graph.Connections)) continue;
                    if (source is null && !input.InputObject.IsSelf)
                        errors.Add(new { code = "missing_input", nodeIndex = i, port = $"i{j}", binding = Binding(input) });
                    else
                        errors.Add(new { code = "missing_value", nodeIndex = i, port = $"i{j}", binding = Binding(input),
                            message = "Supply a non-empty value or connect a source where allowed. Ask the user if unclear." });
                }
            if (graph.Nodes[i] is KnotNodeViewModel knot && !graph.Connections.Any(e => e.Target == knot.Connector))
                errors.Add(new { code = "missing_knot_source", nodeIndex = i });
        }
        return errors;
    }
}
