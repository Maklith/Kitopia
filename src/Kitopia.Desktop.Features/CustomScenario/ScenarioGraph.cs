using System.Numerics;
using System.Collections.ObjectModel;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario;

internal static class ScenarioGraph
{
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

    public static bool HasCycle(IEnumerable<ConnectionItem> connections)
    {
        var edges = connections.ToArray();
        var visiting = new HashSet<ScenarioNodeBase>();
        var visited = new HashSet<ScenarioNodeBase>();

        bool Visit(ScenarioNodeBase node)
        {
            if (visiting.Contains(node)) return true;
            if (!visited.Add(node)) return false;

            visiting.Add(node);
            foreach (var edge in edges.Where(edge => edge.Source.Source == node))
                if (Visit(edge.Target.Source)) return true;
            visiting.Remove(node);
            return false;
        }

        return edges.Any(edge => Visit(edge.Source.Source));
    }

    public static bool WouldCreateCycle(IEnumerable<ConnectionItem> connections, ConnectorItem source,
        ConnectorItem target)
    {
        if (source.Source == target.Source) return true;

        var replacedFlowOutput = source.InputObject.SerializeType == typeof(NodeConnectorClass);
        var pending = new Stack<ScenarioNodeBase>();
        var visited = new HashSet<ScenarioNodeBase>();
        pending.Push(target.Source);
        while (pending.TryPop(out var node))
        {
            if (node == source.Source) return true;
            if (!visited.Add(node)) continue;
            foreach (var edge in connections)
                if (edge.Source.Source == node && (!replacedFlowOutput || edge.Source != source))
                    pending.Push(edge.Target.Source);
        }

        return false;
    }

    public static IEnumerable<ScenarioNodeBase> GetFlowSuccessors(ScenarioNodeBase node,
        ObservableCollection<ConnectionItem> connections)
    {
        IEnumerable<ConnectorItem> outputs = node switch
        {
            ScenarioMethodNode methodNode => methodNode.Output.Where(output =>
                output.InputObject.SerializeType == typeof(NodeConnectorClass) &&
                !output.IsNotUsed),
            KnotNodeViewModel { Connector: { } port } when port.InputObject.SerializeType == typeof(NodeConnectorClass) =>
                [port],
            _ => []
        };

        foreach (var output in outputs)
            foreach (var edge in connections.Where(edge => edge.Source == output))
                yield return edge.Target.Source;
    }

    public static IEnumerable<ScenarioNodeBase> GetDataSuccessors(ScenarioNodeBase node,
        ObservableCollection<ConnectionItem> connections)
    {
        IEnumerable<ConnectorItem> outputs = node switch
        {
            ScenarioMethodNode methodNode => methodNode.Output.Where(output =>
                output.InputObject.SerializeType != typeof(NodeConnectorClass)),
            KnotNodeViewModel { Connector: { } port } when port.InputObject.SerializeType != typeof(NodeConnectorClass) =>
                [port],
            _ => []
        };

        foreach (var output in outputs)
            foreach (var edge in connections.Where(edge => edge.Source == output &&
                         edge.Target.InputObject.SerializeType != typeof(NodeConnectorClass)))
                yield return edge.Target.Source;
    }

    public static IEnumerable<ScenarioNodeBase> GetDataDependencies(ScenarioNodeBase node,
        ObservableCollection<ConnectionItem> connections)
    {
        IEnumerable<ConnectorItem> inputs = node switch
        {
            ScenarioMethodNode methodNode => methodNode.Input.Where(input =>
                input.InputObject.SerializeType != typeof(NodeConnectorClass)),
            KnotNodeViewModel { Connector: { } port } => [port],
            _ => []
        };

        foreach (var input in inputs)
            foreach (var edge in connections.Where(edge => edge.Target == input))
                yield return edge.Source.Source;
    }

    public static bool HasFlowInput(ScenarioNodeBase node, ObservableCollection<ConnectionItem> connections)
    {
        if (node is KnotNodeViewModel knot)
            return connections.Any(edge => edge.Target == knot.Connector &&
                (edge.Source.InputObject.SerializeType == typeof(NodeConnectorClass) ||
                 edge.Source.Source is KnotNodeViewModel previous && HasFlowInput(previous, connections)));

        return node is ScenarioMethodNode methodNode && methodNode.Input.Any(input =>
            input.InputObject.SerializeType == typeof(NodeConnectorClass) &&
            connections.Any(edge => edge.Target == input));
    }
}
