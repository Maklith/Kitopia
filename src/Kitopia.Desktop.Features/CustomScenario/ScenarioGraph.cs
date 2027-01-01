using System.Collections.ObjectModel;
using System.Numerics;
using Kitopia.Desktop.Features.Utils;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario;

internal sealed class ScenarioGraph(ObservableCollection<ConnectionItem> connections)
{
    // Index one stable wiring snapshot per run or function frame. Never cache it on an editable scenario.
    internal ILookup<ConnectorItem, ConnectorItem> Sources => field ??= connections.ToLookup(e => e.Target, e => e.Source);
    internal ILookup<ConnectorItem, ConnectorItem> Targets => field ??= connections.ToLookup(e => e.Source, e => e.Target);
    internal ILookup<ScenarioNodeBase, ConnectionItem> Incoming => field ??= connections.ToLookup(e => e.Target.Source);
    internal ILookup<ScenarioNodeBase, ConnectionItem> Outgoing => field ??= connections.ToLookup(e => e.Source.Source);

    // Derived nodes may override the public validation or invocation hooks.
    internal bool InputDataIsEnough(ScenarioNodeBase node) => node switch
    {
        ScenarioMethodNode method when method.GetType() == typeof(ScenarioMethodNode) => method.CheckInputs(connections, Sources),
        KnotNodeViewModel knot when knot.GetType() == typeof(KnotNodeViewModel) => knot.Connector is { } port && Sources.Contains(port),
        _ => node.InputDataIsEnough(connections)
    };

    internal ValueTask<bool> InvokeAsync(ScenarioNodeBase node, CancellationToken token,
        ObservableDictionary<string, CustomScenarioValue> values,
        ObservableDictionary<string, CustomScenarioValue> tempValues,
        ObservableDictionary<string, CustomScenarioValue> inputs) => node switch
    {
        ScenarioMethodNode method when method.GetType() == typeof(ScenarioMethodNode) =>
            method.InvokeWithTargetsAsync(token, Targets, values, tempValues, inputs),
        KnotNodeViewModel { Connector: { } port } knot when knot.GetType() == typeof(KnotNodeViewModel) =>
            new ValueTask<bool>(knot.Forward(Targets[port])),
        _ => node.InvokeAsync(token, connections, values, tempValues, inputs)
    };

    internal static bool CanAssign(Type source, Type target) => source == typeof(NodeConnectorClass) || target == typeof(NodeConnectorClass)
        ? source == target
        : target == typeof(System.Collections.IEnumerable)
            ? source == typeof(object) || source == target || source.IsArray || source.GetInterfaces().Append(source)
                .Any(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            : source == typeof(object) || target.IsAssignableFrom(source) ||
              source == typeof(int) && (target == typeof(double) || target == typeof(BigInteger));

    public static bool CanConnect(ConnectorItem source, ConnectorItem target)
    {
        if (source.Source == target.Source ||
            source.ConnectorType == ConnectorType.Custom || target.ConnectorType == ConnectorType.Custom ||
            source.ConnectorType == target.ConnectorType && source.ConnectorType != ConnectorType.Both)
            return false;

        if (source.ConnectorType == ConnectorType.Input || target.ConnectorType == ConnectorType.Output)
            (source, target) = (target, source);

        return !target.OnlySelfInput && CanAssign(source.EffectiveType, target.InputObject.SerializeType);
    }

    internal static void CopyGraph(CustomScenario source, CustomScenario draft, Action<ConnectionItem, Avalonia.Point>? split,
        IReadOnlySet<ScenarioNodeBase>? component = null)
    {
        var ports = new Dictionary<ConnectorItem, ConnectorItem>();
        foreach (var node in component ?? source.Nodes.AsEnumerable())
        {
            var copy = node.Copy() ?? throw new NotSupportedException(node.GetType().FullName);
            if (component != null) copy.DebugSource = node;
            draft.Nodes.Add(copy);
            if (node is ScenarioMethodNode method && copy is ScenarioMethodNode edited)
            {
                foreach (var pair in method.Input.Zip(edited.Input)) ports.Add(pair.First, pair.Second);
                foreach (var pair in method.Output.Zip(edited.Output)) ports.Add(pair.First, pair.Second);
            }
            else if (node is KnotNodeViewModel { Connector: { } original } &&
                     copy is KnotNodeViewModel { Connector: { } copied })
                ports.Add(original, copied);
        }
        foreach (var edge in source.Connections)
        {
            if (component != null && !component.Contains(edge.Source.Source)) continue;
            var copy = new ConnectionItem { Source = ports[edge.Source], Target = ports[edge.Target] };
            if (split != null) copy.Init(split);
            draft.Connections.Add(copy);
        }
        if (component == null) InferTypes(draft);
    }

    internal static void InferTypes(CustomScenario graph)
    {
        // Only narrow dynamic outputs with a statically known source. Calls and mixed values stay dynamic.
        var dynamicPorts = graph.Nodes.OfType<ScenarioMethodNode>()
            .Where(n => n.ScenarioMethod?.Type is ScenarioMethodType.Select or ScenarioMethodType.ListAt or
                ScenarioMethodType.ForEach or ScenarioMethodType.Expression or ScenarioMethodType.DictionaryGet or
                ScenarioMethodType.ListAppend or ScenarioMethodType.ListMerge or ScenarioMethodType.ListDistinct)
            .SelectMany(n => n.Output)
            .Concat(graph.Nodes.OfType<KnotNodeViewModel>().Select(knot => knot.Connector).OfType<ConnectorItem>())
            .Where(p => p.InputObject.SerializeType == typeof(object)).ToArray();
        if (dynamicPorts.Length == 0) return;
        var sources = graph.Connections.ToLookup(edge => edge.Target, edge => edge.Source);
        var inferred = new Dictionary<ConnectorItem, Type>();
        foreach (var port in dynamicPorts) port.EffectiveType = Resolve(port, 0);

        Type Resolve(ConnectorItem? port, int depth)
        {
            if (port == null || depth > 128) return typeof(object);
            if (inferred.TryGetValue(port, out var cached)) return cached;
            inferred[port] = typeof(object);
            if (port.Source is KnotNodeViewModel) return inferred[port] = Resolve(sources[port].FirstOrDefault(), depth + 1);
            if (port.InputObject.SerializeType != typeof(object) || port.Source is not ScenarioMethodNode node)
                return inferred[port] = port.InputObject.SerializeType;
            ConnectorItem? Source(int index) => index < node.Input.Count ? sources[node.Input[index]].FirstOrDefault() : null;
            Type Input(int index) => Resolve(Source(index), depth + 1);
            Type? Element(int index) => ScenarioData.ElementType(Input(index));
            var kind = node.ScenarioMethod?.Type;
            Type? type = kind switch
            {
                ScenarioMethodType.Select when Input(2) == Input(3) => Input(2),
                ScenarioMethodType.ListAt or ScenarioMethodType.ForEach => Element(1),
                ScenarioMethodType.Expression => ScenarioExpression.Infer(node.Input[1].RuntimeValue as string ?? ""),
                ScenarioMethodType.ListAppend when Input(2) != typeof(object) &&
                    (Source(1) == null || Element(1) == Input(2)) => Input(2).MakeArrayType(),
                ScenarioMethodType.ListMerge when Element(1) == Element(2) => Element(1)?.MakeArrayType(),
                ScenarioMethodType.ListDistinct => Element(1)?.MakeArrayType(),
                _ => null
            };
            if (kind == ScenarioMethodType.DictionaryGet && Source(2) == null && node.Input[2].RuntimeValue is string key &&
                Source(1)?.Source is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Record } record)
            {
                try { type = ScenarioData.Schema(record.Input[2].RuntimeValue as string ?? "").GetValueOrDefault(key); }
                catch (FormatException) { /* A partially edited schema has no reliable field types. */ }
            }
            return inferred[port] = type ?? typeof(object);
        }
    }

    private bool? _containsCycle;
    internal bool ContainsCycle => _containsCycle ??= HasCycle(Outgoing);

    public static bool HasCycle(IEnumerable<ConnectionItem> connections) =>
        HasCycle(connections.ToLookup(edge => edge.Source.Source));

    private static bool HasCycle(ILookup<ScenarioNodeBase, ConnectionItem> outgoing)
    {
        // Only nodes with outgoing edges can be part of a cycle.
        var visiting = new Dictionary<ScenarioNodeBase, bool>(outgoing.Count);
        bool Visit(ScenarioNodeBase node)
        {
            if (visiting.TryGetValue(node, out var active)) return active;
            visiting.Add(node, true);
            foreach (var edge in outgoing[node])
            {
                var target = edge.Target.Source;
                if (outgoing.Contains(target) && Visit(target)) return true;
            }
            visiting[node] = false;
            return false;
        }

        return outgoing.Any(group => Visit(group.Key));
    }

    public static bool WouldCreateCycle(IEnumerable<ConnectionItem> connections, ConnectorItem source,
        ConnectorItem target)
    {
        if (source.Source == target.Source) return true;

        var replacedFlowOutput = source.InputObject.SerializeType == typeof(NodeConnectorClass);
        var outgoing = connections.ToLookup(edge => edge.Source.Source);
        var pending = new Stack<ScenarioNodeBase>();
        var visited = new HashSet<ScenarioNodeBase>();
        pending.Push(target.Source);
        while (pending.TryPop(out var node))
        {
            if (node == source.Source) return true;
            if (!visited.Add(node)) continue;
            foreach (var edge in outgoing[node])
                if (!replacedFlowOutput || edge.Source != source)
                    pending.Push(edge.Target.Source);
        }

        return false;
    }

    internal HashSet<ScenarioNodeBase> Descendants(IEnumerable<ConnectorItem> outputs)
    {
        var pending = new Stack<ScenarioNodeBase>(outputs.SelectMany(port => Targets[port]).Select(target => target.Source));
        var visited = new HashSet<ScenarioNodeBase>();
        while (pending.TryPop(out var node))
        {
            if (!visited.Add(node)) continue;
            foreach (var edge in Outgoing[node])
            {
                if (node is ScenarioMethodNode { ScenarioMethod.HasBody: true } nested &&
                    nested.Output.IndexOf(edge.Source) < nested.ScenarioMethod.BodyPorts) continue;
                pending.Push(edge.Target.Source);
            }
        }
        return visited;
    }

    public IEnumerable<ScenarioNodeBase> GetFlowSuccessors(ScenarioNodeBase node)
    {
        if (node is KnotNodeViewModel { Connector: { } port } && port.InputObject.SerializeType == typeof(NodeConnectorClass))
            foreach (var target in Targets[port]) yield return target.Source;
        if (node is not ScenarioMethodNode method) yield break;
        for (var i = 0; i < method.Output.Count; i++)
        {
            var output = method.Output[i];
            if (output.InputObject.SerializeType != typeof(NodeConnectorClass) || output.IsNotUsed) continue;
            foreach (var target in Targets[output]) yield return target.Source;
        }
    }

    public IEnumerable<ScenarioNodeBase> GetDataSuccessors(ScenarioNodeBase node)
    {
        if (node is KnotNodeViewModel { Connector: { } port } && port.InputObject.SerializeType != typeof(NodeConnectorClass))
            foreach (var target in Targets[port])
                if (target.InputObject.SerializeType != typeof(NodeConnectorClass)) yield return target.Source;
        if (node is not ScenarioMethodNode method) yield break;
        for (var i = 0; i < method.Output.Count; i++)
        {
            var output = method.Output[i];
            if (output.InputObject.SerializeType == typeof(NodeConnectorClass)) continue;
            foreach (var target in Targets[output])
                if (target.InputObject.SerializeType != typeof(NodeConnectorClass))
                    yield return target.Source;
        }
    }

    public IEnumerable<ScenarioNodeBase> GetDataDependencies(ScenarioNodeBase node)
    {
        if (node is KnotNodeViewModel { Connector: { } port })
            foreach (var source in Sources[port]) yield return source.Source;
        if (node is not ScenarioMethodNode method) yield break;
        for (var i = 0; i < method.Input.Count; i++)
        {
            var input = method.Input[i];
            if (input.InputObject.SerializeType == typeof(NodeConnectorClass)) continue;
            foreach (var source in Sources[input]) yield return source.Source;
        }
    }

    public bool HasFlowInput(ScenarioNodeBase node)
    {
        if (node is KnotNodeViewModel { Connector: { } port })
            return Sources[port].Any(source => source.InputObject.SerializeType == typeof(NodeConnectorClass) ||
                source.Source is KnotNodeViewModel previous && HasFlowInput(previous));

        return node is ScenarioMethodNode methodNode && methodNode.Input.Any(input =>
            input.InputObject.SerializeType == typeof(NodeConnectorClass) && Sources.Contains(input));
    }
}
