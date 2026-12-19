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

        return !target.OnlySelfInput && CanAssign(source.InputObject.SerializeType, target.InputObject.SerializeType);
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
            KnotNodeViewModel knot when knot.Connector.InputObject.SerializeType == typeof(NodeConnectorClass) =>
                [knot.Connector],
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
            KnotNodeViewModel knot when knot.Connector.InputObject.SerializeType != typeof(NodeConnectorClass) =>
                [knot.Connector],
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
            KnotNodeViewModel knot => [knot.Connector],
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
