using System.Security.Cryptography;
using System.Text.Json;
using Rect = Avalonia.Rect;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Localization;
using ModelContextProtocol;
using PluginCore;
using PluginCore.CustomScenario;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace Kitopia.Desktop.Features.Mcp;

internal sealed class ScenarioDraft
{
    internal readonly Scenario? Original;
    internal readonly string? OriginalVersion;
    internal readonly string Id = Guid.NewGuid().ToString("N");
    internal Scenario Graph { get; private set; }
    internal Dictionary<string, ScenarioNodeBase> Nodes { get; private set; }
    internal int Revision { get; private set; }
    internal bool ArrangePreview { get; private set; }

    internal ScenarioDraft(Scenario? original)
    {
        Original = original;
        OriginalVersion = original == null ? null : Version(original);
        Graph = original == null ? ScenarioGraphEditing.Create() : Copy(original);
        Nodes = Index(Graph);
    }

    // Includes editor changes that have not yet been written to disk. Never return the serialized object to MCP.
    internal static string Version(Scenario graph) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(graph, ConfigManger.DefaultOptions)));

    internal static Dictionary<string, ScenarioNodeBase> Index(Scenario graph) => graph.Nodes
        .Select((node, i) => (id: i switch { 0 => "start", 1 => "tick", _ => "n" + i }, node))
        .ToDictionary(pair => pair.id, pair => pair.node, StringComparer.Ordinal);

    internal static Scenario Copy(Scenario source)
    {
        if (source.IsOffline) throw new McpException("OFFLINE_DRAFT");
        // A draft must never acquire the original scenario's local hotkey bindings.
        var graph = new Scenario
        {
            Uuid = source.Uuid, Name = source.Name, Description = source.Description, SchedulesEnabled = source.SchedulesEnabled,
            CreatedWith = source.CreatedWith,
            Dependencies = new(source.Dependencies, StringComparer.Ordinal), AutoDependencyNames = [.. source.AutoDependencyNames],
            ActionSurfaces = source.ActionSurfaces, IsHaveInputValue = source.IsHaveInputValue,
            AutoTriggers = [.. source.AutoTriggers], TickIntervalSecond = source.TickIntervalSecond,
            InputValue = CopyValues(source.InputValue), Values = CopyValues(source.Values), TempValue = CopyValues(source.TempValue)
        };
        graph.AutoCreatedInputNames.UnionWith(source.AutoCreatedInputNames);
        try
        {
            ScenarioGraph.CopyGraph(source, graph, null);
            return graph;
        }
        catch
        {
            graph.Dispose();
            throw;
        }
    }

    private static ObservableDictionary<string, CustomScenarioValue> CopyValues(ObservableDictionary<string, CustomScenarioValue> source)
    {
        var result = new ObservableDictionary<string, CustomScenarioValue>();
        foreach (var (name, value) in source)
            result.Add(name, new(value.SerializeType, value.Value!) { IsSelf = value.IsSelf, ShowType = value.ShowType });
        return result;
    }

    internal object? Apply(JsonElement operations, IActionRegistry? registry, string[]? triggers, CancellationToken token,
        bool dryRun = false, string? planId = null, bool includeGraph = false)
    {
        if (operations.ValueKind != JsonValueKind.Array || operations.GetArrayLength() > 128)
            throw new McpException("Expected a batch of at most 128 operations");
        if (triggers != null && (triggers.Length > 32 || triggers.Any(t => !CustomScenarioGlobe.IsValidTrigger(t))))
            throw new McpException("UNKNOWN_TRIGGER");
        var next = Copy(Graph);
        var committed = false;
        try
        {
            var keys = Nodes.ToDictionary(p => p.Value, p => p.Key);
            var nodes = Graph.Nodes.Zip(next.Nodes).ToDictionary(pair => keys[pair.First], pair => pair.Second, StringComparer.Ordinal);
            var catalog = new ScenarioCatalog(registry, next);
            var arrange = ScenarioGraphEditing.Apply(next, nodes, operations, catalog.Create, Original != null);
            if (triggers != null)
            {
                next.AutoTriggers = [.. triggers.Select(ScenarioExternalTrigger.Canonicalize)
                    .Distinct(StringComparer.Ordinal)];
            }
            if (nodes.Count > 512 || next.Connections.Count > 2048) throw new McpException("GRAPH_LIMIT");
            token.ThrowIfCancellationRequested();
            if (dryRun || includeGraph) catalog.CheckAvailability();
            if (dryRun) return Diagnostics(next, nodes, true, planId, includeGraph);
            token.ThrowIfCancellationRequested();
            Nodes = nodes;
            ArrangePreview = arrange || Original == null;
            committed = true;
        }
        finally
        {
            if (!committed) next.Dispose();
        }
        Graph.Dispose();
        Graph = next;
        Revision++;
        return null;
    }

    internal static IEnumerable<object> ExecutionWarnings(Scenario graph, Dictionary<string, ScenarioNodeBase> nodes)
    {
        foreach (var (id, node) in nodes)
        {
            if (node is not ScenarioMethodNode method || method.ScenarioMethod?.Type != ScenarioMethodType.PluginMethod ||
                ScenarioCatalog.TypeId(method) != "plugin:kitopiaex:ffmpeg.compress_images") continue;

            if (graph.Connections.Any(edge => edge.Target.Source == method && edge.Target.BindingName == "paths" &&
                    edge.Source.Source is ScenarioMethodNode source && source.ScenarioMethod?.Type == ScenarioMethodType.PluginMethod &&
                    ScenarioCatalog.TypeId(source) == "plugin:kitopiaex:path.move-many"))
                yield return new { code = "MOVE_BEFORE_COMPRESSION", node = id,
                    message = "Compression failure leaves originals moved. Compress first, then move the original input list, not the new copies." };

            object? Literal(string name) => method.Input.FirstOrDefault(p => p.BindingName == name && !p.IsConnected && p.InputObject.IsSelf)?.InputObject.Value;
            if (Literal("lossless") is true && Literal("format")?.ToString() is "Original" or "JPEG")
                yield return new { code = "LOSSLESS_NOT_GUARANTEED", node = id,
                    message = "JPEG encoding is lossy even at quality 100. Use WebP or PNG with lossless=true for mixed inputs." };
        }
    }

    internal object Diagnostics(Scenario graph, Dictionary<string, ScenarioNodeBase> nodes, bool dryRun = false,
        string? planId = null, bool includeGraph = false, string? warning = null)
    {
        var errors = ScenarioGraphEditing.Validate(graph);
        var compatibility = ScenarioDependencies.Check(graph);
        var bounds = nodes.Select(pair => (pair.Key, Box: new Rect(pair.Value.Location,
            ScenarioGraphEditing.EstimateSize(pair.Value)))).OrderBy(item => item.Box.X).ToArray();
        var warnings = ExecutionWarnings(graph, nodes).Take(10).ToList();
        var executionCount = warnings.Count;
        var maxWarnings = executionCount + 10;
        for (var i = 0; i < bounds.Length && warnings.Count < maxWarnings; i++)
            for (var j = i + 1; j < bounds.Length && bounds[j].Box.X < bounds[i].Box.Right && warnings.Count < maxWarnings; j++)
                if (bounds[i].Box.Intersects(bounds[j].Box))
                    warnings.Add(new { code = "NODE_OVERLAP", nodes = new[] { bounds[i].Key, bounds[j].Key } });
        return new { draftId = includeGraph && !dryRun ? Id : null, Revision, dryRun, warning,
            graph = includeGraph ? Describe(graph, nodes, 0, 30, compact: true) : null,
            planId = errors.Count == 0 && compatibility.IsCompatible ? planId : null,
            valid = errors.Count == 0 && compatibility.IsCompatible, graphValid = errors.Count == 0,
            formatVersion = ScenarioDependencies.CurrentFormat,
            dependencies = compatibility.Dependencies, dependencyIssues = compatibility.Issues,
            layoutValid = warnings.Count == executionCount, layoutBasis = "estimated", warnings,
            execution = "not_tested", nodes = nodes.Count, edges = graph.Connections.Count, errors = errors.Take(30) };
    }

    internal static object Describe(Scenario graph, Dictionary<string, ScenarioNodeBase> nodes, int offset, int limit,
        bool compact = false, bool layout = false)
    {
        var ids = nodes.ToDictionary(p => p.Value, p => p.Key);
        offset = Math.Max(0, offset);
        var page = graph.Nodes.Skip(offset).Take(Math.Clamp(limit, 1, 30)).ToHashSet();
        string Address(ConnectorItem port) => ids[port.Source] + "." + ScenarioCatalog.PortKey(port);
        return new
        {
            graph.Name, graph.Description, entries = graph.Definition.Surfaces.ToString(),
            triggers = graph.AutoTriggers, schedulesEnabled = graph.SchedulesEnabled,
            inputs = graph.InputValue.Keys, variables = graph.Values.Keys,
            temporary = graph.TempValue.Keys, total = nodes.Count,
            nextOffset = offset < nodes.Count - page.Count ? offset + page.Count : (int?)null,
            nodes = graph.Nodes.Where(page.Contains).Select(node => new
            {
                id = ids[node], name = Lang.Get(node.Title ?? ""),
                type = node is ScenarioMethodNode m ? ScenarioCatalog.TypeId(m) : "knot",
                position = layout ? new { node.Location.X, node.Location.Y } : null,
                ports = !compact && node is ScenarioMethodNode method ? ScenarioCatalog.Ports(method, false) : null
            }),
            connections = graph.Connections.Where(edge => page.Contains(edge.Source.Source))
                .Select(edge => new { from = Address(edge.Source), to = Address(edge.Target) })
        };
    }
}
