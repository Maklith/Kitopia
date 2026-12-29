using System.Collections;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Localization;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario;

public partial class CustomScenario
{
    internal void ResizeControlInputs(ScenarioMethodNode node, int count)
    {
        if (node.ScenarioMethod is not { } method) throw new InvalidOperationException(nameof(node.ScenarioMethod));
        DetachNode(node);
        while (node.Input.Count > count + 2) node.Input.RemoveAt(node.Input.Count - 1);
        if (method.Type == ScenarioMethodType.Switch)
            while (node.Output.Count > count + 1) node.Output.RemoveAt(node.Output.Count - 1);
        ScenarioMethod.AddInputs(node, count);
        AttachNode(node);
    }

    // A scope owns its body, not its continuation. Never enter another scope via a captured flow edge.
    internal Dictionary<ScenarioNodeBase, ScenarioMethodNode>? GetIterationOwners()
    {
        var owners = new Dictionary<ScenarioNodeBase, ScenarioMethodNode>();
        var bodies = new Dictionary<ScenarioMethodNode, HashSet<ScenarioNodeBase>>();
        var outgoing = Connections.ToLookup(edge => edge.Source.Source);
        foreach (var loop in Nodes.OfType<ScenarioMethodNode>())
        {
            if (loop.ScenarioMethod is not { HasBody: true } method) continue;
            var ports = method.BodyPorts;
            if (method.Type == ScenarioMethodType.ForEach && (loop.Output.Count != 5 || loop.Input.Count != 2)) return null;
            var body = Descendants(loop.Output.Take(ports), outgoing);
            if (body.Contains(loop) || body.Overlaps(Descendants(loop.Output.Skip(ports), outgoing))) return null;
            bodies.Add(loop, body);
            if (method.Type is not (ScenarioMethodType.While or ScenarioMethodType.WaitUntil)) continue;

            // Poll a private data expression, never replay a shared producer or a flow-controlled side effect.
            if (loop.Input.Count < 2 || !ScenarioGraph.HasFlowInput(loop, Connections)) return null;
            var pending = new Stack<ScenarioNodeBase>(loop.Input[1].GetSourceOrNextPointItems(Connections, true));
            var predicate = new HashSet<ScenarioNodeBase>();
            while (pending.TryPop(out var source))
            {
                if (source is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Default }) continue;
                if (!predicate.Add(source)) continue;
                if (source is ScenarioMethodNode { ScenarioMethod.HasBody: true } || ScenarioGraph.HasFlowInput(source, Connections) ||
                    !body.Add(source)) return null;
                foreach (var dependency in ScenarioGraph.GetDataDependencies(source, Connections)) pending.Push(dependency);
            }
            if (predicate.Any(node => outgoing[node].Any(edge => edge.Target != loop.Input[1] &&
                    !predicate.Contains(edge.Target.Source)))) return null;
        }

        // An outer data port (e.g. the current file) can feed a nested retry body directly.
        // Let the inner scope reset and execute that consumer; unrelated bodies may never share it.
        foreach (var (scope, body) in bodies)
        {
            foreach (var member in body)
            {
                if (owners.TryAdd(member, scope)) continue;
                var other = owners[member];
                if (bodies[other].Contains(scope)) owners[member] = scope;
                else if (!body.Contains(other)) return null;
            }
        }

        var collectors = new HashSet<ScenarioMethodNode>();
        foreach (var node in Nodes.OfType<ScenarioMethodNode>())
        {
            var owner = owners.GetValueOrDefault(node);
            if (node.ScenarioMethod?.Type == ScenarioMethodType.Collect &&
                (owner?.ScenarioMethod?.Type != ScenarioMethodType.ForEach || !collectors.Add(owner) ||
                 node.Input.Count != 3 || !Connections.Any(edge => edge.Target == node.Input[1]))) return null;
            if (node.ScenarioMethod?.Type is ScenarioMethodType.Break or ScenarioMethodType.Continue &&
                owner?.ScenarioMethod?.Type is not (ScenarioMethodType.ForEach or ScenarioMethodType.Repeat or ScenarioMethodType.While))
                return null;
        }
        foreach (var edge in Connections)
        {
            var owner = owners.GetValueOrDefault(edge.Target.Source);
            if (owner != null && edge.Source.InputObject.SerializeType == typeof(NodeConnectorClass) &&
                edge.Source.Source != owner && owners.GetValueOrDefault(edge.Source.Source) != owner) return null;
        }
        return owners;
    }

    private HashSet<ScenarioNodeBase> Descendants(IEnumerable<ConnectorItem> outputs,
        ILookup<ScenarioNodeBase, ConnectionItem> outgoing)
    {
        var pending = new Stack<ScenarioNodeBase>(outputs.SelectMany(port => port.GetSourceOrNextPointItems(Connections, false)));
        var visited = new HashSet<ScenarioNodeBase>();
        while (pending.TryPop(out var node))
        {
            if (!visited.Add(node)) continue;
            foreach (var edge in outgoing[node])
            {
                if (node is ScenarioMethodNode { ScenarioMethod.HasBody: true } nested &&
                    nested.Output.IndexOf(edge.Source) < nested.ScenarioMethod.BodyPorts) continue;
                pending.Push(edge.Target.Source);
            }
        }
        return visited;
    }

    private static bool Exited(IEnumerable<ScenarioNodeBase> completed) => completed.Any(node =>
        node is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Stop or ScenarioMethodType.Return or ScenarioMethodType.FunctionReturn });

    // Policy belongs to the host, never to a saved graph. All nested bodies share this phase's budget.
    private sealed class ExecutionPhase(Dictionary<ScenarioNodeBase, ScenarioMethodNode> owners, CustomScenario program,
        Dictionary<string, HashSet<ScenarioNodeBase>> functions, int remaining)
    {
        internal Dictionary<ScenarioNodeBase, ScenarioMethodNode> Owners { get; } = owners;
        internal CustomScenario Program { get; } = program;
        internal Dictionary<string, HashSet<ScenarioNodeBase>> Functions { get; } = functions;
        internal ExecutionPhase? Root { get; }
        internal int Depth { get; }
        internal bool InParallel { get; }
        internal object? Argument { get; }
        internal object? Result { get; set; }

        internal ExecutionPhase(ExecutionPhase caller, Dictionary<ScenarioNodeBase, ScenarioMethodNode> scopedOwners,
            object? argument, bool parallel) : this(scopedOwners, caller.Program, caller.Functions, 0)
        {
            Root = caller.Root ?? caller;
            Depth = caller.Depth + 1;
            InParallel = parallel || caller.InParallel;
            Argument = argument;
        }

        internal void EnterBody()
        {
            if (Interlocked.Decrement(ref remaining) < 0)
                throw new ScenarioLimitException(Lang.Get("lang.kitopia.flow.quotaExceeded"));
        }
    }

    internal sealed class ScenarioLimitException(string message) : InvalidOperationException(message);

    private async Task ExecuteScopeAsync(ScenarioMethodNode loop, ObservableDictionary<string, CustomScenarioValue> inputs,
        CancellationToken token, HashSet<ScenarioNodeBase> executed, IReadOnlySet<ScenarioNodeBase>? available,
        ExecutionPhase phase)
    {
        var owners = phase.Owners;
        var started = DateTime.Now;
        var outer = new HashSet<ScenarioNodeBase>(executed) { loop };
        if (available is not null) outer.UnionWith(available);
        var body = owners.Where(pair => pair.Value == loop).Select(pair => pair.Key).ToArray();
        var captures = Connections.Where(edge => owners.GetValueOrDefault(edge.Target.Source) == loop &&
            edge.Source.Source != loop && owners.GetValueOrDefault(edge.Source.Source) != loop).ToArray();
        var outputs = loop.Output;
        foreach (var port in outputs)
        {
            port.InputObject.Value = null;
            port.Preview = null;
            port.IsNotUsed = false;
        }
        var kind = loop.ScenarioMethod?.Type ?? throw new InvalidOperationException(Lang.Get("lang.kitopia.nodes.invalid"));
        var completed = new HashSet<ScenarioNodeBase>();
        void Prepare()
        {
            token.ThrowIfCancellationRequested();
            completed.Clear();
            foreach (var node in body) node.ResetData();
            foreach (var edge in captures)
                if (outer.Contains(edge.Source.Source)) edge.Target.Receive(edge.Source.RuntimeValue, edge.Source.Preview);
        }
        void FinishIteration()
        {
            // Lazily evaluated external dependencies survive the next iteration, including their images.
            foreach (var node in completed)
                if ((owners.GetValueOrDefault(node) != loop || node is ScenarioMethodNode
                        { ScenarioMethod.Type: ScenarioMethodType.Return or ScenarioMethodType.FunctionReturn or ScenarioMethodType.Stop }) && outer.Add(node))
                    executed.Add(node);
            ReleaseRunImages(outer);
        }
        async Task<bool> RunBody(int iteration)
        {
            (phase.Root ?? phase).EnterBody();
            var index = kind == ScenarioMethodType.ForEach ? 2 : 1;
            outputs[index].InputObject.Value = iteration;
            loop.PublishOutputs(outputs.Skip(1).Take(index), Connections);
            try
            {
                await ExecuteBranchAsync(loop, inputs, token, outer, phase, loop, completed).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return !completed.Any(node => node is ScenarioMethodNode { ScenarioMethod.Type:
                    ScenarioMethodType.Break or ScenarioMethodType.Return or ScenarioMethodType.FunctionReturn or ScenarioMethodType.Stop });
            }
            finally { FinishIteration(); }
        }
        async Task<bool> CheckCondition(CancellationToken checkToken)
        {
            var source = loop.Input[1].GetSourceOrNextPointItems(Connections, true).Single();
            if (await TryInvokeNodeAsync(source, inputs, completed, outer, false, checkToken, phase).ConfigureAwait(false) != true ||
                loop.Input[1].RuntimeValue is not bool condition)
                throw new InvalidOperationException(Lang.Get("lang.kitopia.nodes.invalid"));
            checkToken.ThrowIfCancellationRequested();
            return condition;
        }
        int Number(int index, int minimum)
        {
            if (loop.Input[index].RuntimeValue is not int value || value < minimum)
                throw new ArgumentOutOfRangeException(loop.Input[index].BindingName);
            return value;
        }

        Prepare();
        switch (kind)
        {
            case ScenarioMethodType.ForEach:
            {
                if (loop.Input[1].RuntimeValue is not IEnumerable items || items is string)
                    throw new InvalidOperationException(Lang.Get("lang.kitopia.nodes.for_each.invalid_list"));
                var collector = body.OfType<ScenarioMethodNode>().SingleOrDefault(n => n.ScenarioMethod?.Type == ScenarioMethodType.Collect);
                var results = new List<string>();
                var index = 0;
                foreach (var item in items)
                {
                    if (index > 0) Prepare();
                    outputs[1].InputObject.Value = item ?? throw new InvalidOperationException(Lang.Get("lang.kitopia.nodes.for_each.invalid_list"));
                    if (!await RunBody(index).ConfigureAwait(false)) break;
                    index++;
                    if (collector != null && completed.Contains(collector) && collector.Input[2].RuntimeValue is true &&
                        !completed.Any(node => node is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Continue }))
                        results.Add((string)collector.Input[1].RuntimeValue!);
                }
                outputs[4].InputObject.Value = results;
                break;
            }
            case ScenarioMethodType.Repeat:
            case ScenarioMethodType.While:
            {
                var limit = Number(loop.Input.Count - 1, kind == ScenarioMethodType.While ? -1 : 0);
                var count = 0;
                while (limit == -1 || count < limit)
                {
                    if (count > 0) Prepare();
                    if (kind == ScenarioMethodType.While && !await CheckCondition(token).ConfigureAwait(false))
                    {
                        FinishIteration();
                        break;
                    }
                    var resume = await RunBody(count).ConfigureAwait(false);
                    count++;
                    if (!resume) break;
                }
                outputs[3].InputObject.Value = count;
                break;
            }
            case ScenarioMethodType.Try:
            {
                var retries = Number(1, 0);
                var delay = Number(2, 0);
                for (var attempt = 1; ; attempt++)
                {
                    outputs[6].InputObject.Value = attempt;
                    try
                    {
                        await RunBody(attempt).ConfigureAwait(false);
                        outputs[3].IsNotUsed = true;
                        outputs[4].InputObject.Value = "";
                        outputs[5].InputObject.Value = "";
                        break;
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested &&
                        ex.GetBaseException() is not (OperationCanceledException or ScenarioLimitException))
                    {
                        if (attempt > retries)
                        {
                            outputs[2].IsNotUsed = true;
                            outputs[4].InputObject.Value = ex.GetBaseException().Message;
                            outputs[5].InputObject.Value = Lang.Get(body.FirstOrDefault(n => n.Status == NodeStatus.Error)?.Title ?? "");
                            break;
                        }
                    }
                    await Task.Delay(delay, token).ConfigureAwait(false);
                    Prepare();
                }
                break;
            }
            case ScenarioMethodType.WaitUntil:
            {
                var timeout = Number(2, 1);
                var delay = Number(3, 1);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(timeout);
                var matched = false;
                try
                {
                    while (true)
                    {
                        try { matched = await CheckCondition(deadline.Token).ConfigureAwait(false); }
                        finally { FinishIteration(); }
                        if (matched) break;
                        await Task.Delay(delay, deadline.Token).ConfigureAwait(false);
                        Prepare();
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested) { }
                outputs[0].IsNotUsed = !matched;
                outputs[1].IsNotUsed = matched;
                outputs[2].InputObject.Value = matched;
                break;
            }
        }
        token.ThrowIfCancellationRequested();
        loop.PublishOutputs(outputs.Skip(loop.ScenarioMethod.BodyPorts), Connections, started);
    }
}
