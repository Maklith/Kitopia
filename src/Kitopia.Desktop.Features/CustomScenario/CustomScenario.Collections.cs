using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Localization;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario;

public partial class CustomScenario
{
    // Ownership follows both data and flow edges, including unselected condition branches.
    // A continuation may only consume the loop's completed outputs, never a previous item's ports.
    internal Dictionary<ScenarioNodeBase, ScenarioMethodNode>? GetIterationOwners()
    {
        var owners = new Dictionary<ScenarioNodeBase, ScenarioMethodNode>();
        if (Nodes.Any(node => node is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Collect } collector &&
                              (collector.Input.Count != 3 || !Connections.Any(edge => edge.Target == collector.Input[1]))))
            return null;
        if (!Connections.Any(edge => edge.Source.Source is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.ForEach } ||
                                     edge.Target.Source is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Collect }))
            return owners;

        var outgoing = Connections.ToLookup(edge => edge.Source.Source);
        foreach (var loop in outgoing.Select(group => group.Key).OfType<ScenarioMethodNode>()
                     .Where(node => node.ScenarioMethod?.Type == ScenarioMethodType.ForEach))
        {
            if (loop.Output.Count != 5 || loop.Input.Count != 2) return null;
            var hasCollector = false;
            foreach (var node in Descendants(loop.Output.Take(3)))
            {
                if (node is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.ForEach } ||
                    !owners.TryAdd(node, loop)) return null;
                if (node is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Collect } collector)
                {
                    if (hasCollector || collector.Input.Count != 3) return null;
                    hasCollector = true;
                }
            }
            if (Descendants(loop.Output.Skip(3)).Any(node => owners.GetValueOrDefault(node) == loop))
                return null;
        }

        foreach (var edge in Connections)
        {
            var owner = owners.GetValueOrDefault(edge.Target.Source);
            if (owner is null)
            {
                if (edge.Target.Source is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Collect })
                    return null;
            }
            else if (edge.Source.InputObject.SerializeType == typeof(NodeConnectorClass) &&
                     edge.Source.Source != owner && owners.GetValueOrDefault(edge.Source.Source) != owner)
                return null;
        }
        return owners;

        IEnumerable<ScenarioNodeBase> Descendants(IEnumerable<ConnectorItem> outputs)
        {
            var pending = new Stack<ScenarioNodeBase>(outputs.SelectMany(port => port.GetSourceOrNextPointItems(Connections, false)));
            var visited = new HashSet<ScenarioNodeBase>();
            while (pending.TryPop(out var node))
            {
                if (!visited.Add(node)) continue;
                yield return node;
                foreach (var edge in outgoing[node]) pending.Push(edge.Target.Source);
            }
        }
    }

    private async Task ExecuteForEachAsync(ScenarioMethodNode loop, ObservableDictionary<string, CustomScenarioValue> inputs,
        CancellationToken token, HashSet<ScenarioNodeBase> executed, IReadOnlySet<ScenarioNodeBase>? available,
        Dictionary<ScenarioNodeBase, ScenarioMethodNode> owners)
    {
        if (loop.Input[1].RuntimeValue is not IReadOnlyList<string> items)
            throw new InvalidOperationException(Lang.Get("lang.kitopia.nodes.for_each.invalid_list"));

        var started = DateTime.Now;
        var outer = new HashSet<ScenarioNodeBase>(executed) { loop };
        if (available is not null) outer.UnionWith(available);
        var body = owners.Where(pair => pair.Value == loop).Select(pair => pair.Key).ToArray();
        var collector = body.OfType<ScenarioMethodNode>().SingleOrDefault(node => node.ScenarioMethod.Type == ScenarioMethodType.Collect);
        var captures = Connections.Where(edge => owners.GetValueOrDefault(edge.Target.Source) == loop &&
            edge.Source.Source != loop && !owners.ContainsKey(edge.Source.Source)).ToArray();
        var results = new List<string>();
        var item = loop.Output[1];
        var index = loop.Output[2];
        var output = loop.Output[4];
        foreach (var port in loop.Output)
        {
            port.InputObject.Value = null;
            port.Preview = null;
        }
        var count = items.Count;
        if (count == 0)
            foreach (var node in body) node.ResetData();
        ConnectorItem[] current = [item, index];
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            foreach (var node in body) node.ResetData();
            foreach (var edge in captures)
                if (outer.Contains(edge.Source.Source))
                    edge.Target.Receive(edge.Source.RuntimeValue, edge.Source.Preview);
            item.InputObject.Value = items[i] ?? throw new InvalidOperationException(Lang.Get("lang.kitopia.nodes.for_each.invalid_list"));
            index.InputObject.Value = i;
            loop.PublishOutputs(current, Connections);

            var completed = await ExecuteBranchAsync(loop, inputs, token, outer, owners, loop).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (collector is not null && completed.Contains(collector) && collector.Input[2].RuntimeValue is true)
                results.Add((string)collector.Input[1].RuntimeValue!);
            // An external data dependency may have been evaluated lazily by the first selected branch.
            // Keep its outputs available to subsequent items and to the enclosing phase.
            foreach (var node in completed)
                if (!owners.ContainsKey(node) && outer.Add(node)) executed.Add(node);
            ReleaseRunImages(outer);
        }

        token.ThrowIfCancellationRequested();
        output.InputObject.Value = results;
        loop.PublishOutputs([output], Connections, started);
    }
}
