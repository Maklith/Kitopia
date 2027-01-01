using System.Collections;
using System.Diagnostics;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Localization;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario;

public partial class CustomScenario
{
    internal CustomScenario? DebugCaller { get; }
    internal ScenarioMethodNode? DebugCallSite { get; }
    internal string? DebugFunction { get; }

    // Call frames do not register hotkeys, editor notifications or a second run.
    private CustomScenario(CustomScenario caller, ScenarioMethodNode site, string name)
    {
        DebugCaller = caller;
        DebugCallSite = site;
        DebugFunction = name;
        foreach (var (key, value) in caller.RunTempValue) TempValue.Add(key, new(value.SerializeType, null));
        foreach (var (key, value) in caller.RunValues) Values.Add(key, new(value.SerializeType, value.Value!));
    }

    // A function is a separate connected component, including its constants and lazy data dependencies.
    // Calls cross this boundary by name, never by a back edge or a connector carrying another frame's state.
    internal Dictionary<string, HashSet<ScenarioNodeBase>>? Functions()
    {
        var functions = new Dictionary<string, HashSet<ScenarioNodeBase>>(StringComparer.Ordinal);
        var methods = Nodes.OfType<ScenarioMethodNode>();
        var definitions = methods.Where(n => n.ScenarioMethod?.Type == ScenarioMethodType.Function).ToArray();
        if (definitions.Length != 0)
        {
            var edges = Connections.SelectMany(e => new[] { (e.Source.Source, e.Target.Source), (e.Target.Source, e.Source.Source) })
                .ToLookup(e => e.Item1, e => e.Item2);
            foreach (var definition in definitions)
            {
                var component = new HashSet<ScenarioNodeBase>();
                if (definition.Input[0].RuntimeValue is not string name || string.IsNullOrWhiteSpace(name) ||
                    !functions.TryAdd(name, component)) return null;
                var pending = new Stack<ScenarioNodeBase>();
                pending.Push(definition);
                while (pending.TryPop(out var node))
                {
                    if (!component.Add(node)) continue;
                    if (node == Nodes[0] || node == Nodes[1] || node != definition && node is ScenarioMethodNode
                        { ScenarioMethod.Type: ScenarioMethodType.Function or ScenarioMethodType.Return or ScenarioMethodType.Stop or ScenarioMethodType.InputVariableGet })
                        return null;
                    foreach (var next in edges[node]) pending.Push(next);
                }
            }
        }
        foreach (var node in methods)
        {
            if (node.ScenarioMethod?.Type == ScenarioMethodType.FunctionReturn && node.IsUsed(Connections) &&
                !functions.Values.Any(component => component.Contains(node))) return null;
            if (node.ScenarioMethod?.Type is not (ScenarioMethodType.Call or ScenarioMethodType.Map or ScenarioMethodType.ParallelCall)
                || !node.IsUsed(Connections)) continue;
            if (node.Input[1].RuntimeValue is not string first || !functions.ContainsKey(first) ||
                node.ScenarioMethod.Type == ScenarioMethodType.ParallelCall &&
                (node.Input[3].RuntimeValue is not string second || !functions.ContainsKey(second))) return null;
        }
        return functions;
    }

    private async Task InvokeFunctionNodeAsync(ScenarioMethodNode node, ExecutionPhase phase,
        ObservableDictionary<string, CustomScenarioValue> inputs, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        var kind = node.ScenarioMethod?.Type ?? throw new InvalidOperationException(Lang.Get("lang.kitopia.nodes.invalid"));
        switch (kind)
        {
            case ScenarioMethodType.Function:
                if (phase.Root == null) throw new InvalidOperationException(Lang.Get("lang.kitopia.flow.functionScope"));
                node.Output[1].InputObject.Value = phase.Argument;
                break;
            case ScenarioMethodType.FunctionReturn:
                phase.Result = node.Input[1].RuntimeValue;
                break;
            case ScenarioMethodType.Call:
                node.Output[1].InputObject.Value = await CallAsync(1, node.Input[2].RuntimeValue, token).ConfigureAwait(false);
                break;
            case ScenarioMethodType.Map:
                if (node.Input[2].RuntimeValue is not IEnumerable items || ScenarioData.ElementType(items.GetType()) == null)
                    throw new InvalidOperationException(Lang.Get("lang.kitopia.nodes.for_each.invalid_list"));
                var results = new List<object?>();
                foreach (var item in items) results.Add(await CallAsync(1, item, token).ConfigureAwait(false));
                node.Output[1].InputObject.Value = ScenarioData.ToArray(results);
                break;
            case ScenarioMethodType.ParallelCall:
                if (phase.InParallel) throw new ScenarioLimitException(Lang.Get("lang.kitopia.flow.parallelLimit"));
                using (var pair = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    async Task<object?> Branch(int index)
                    {
                        try { return await CallAsync(index, node.Input[index + 1].RuntimeValue, pair.Token).ConfigureAwait(false); }
                        catch { await pair.CancelAsync().ConfigureAwait(false); throw; }
                    }
                    var both = Task.WhenAll(Branch(1), Branch(3));
                    try
                    {
                        var joined = await both.ConfigureAwait(false);
                        node.Output[1].InputObject.Value = joined[0];
                        node.Output[2].InputObject.Value = joined[1];
                    }
                    catch when (both.Exception?.InnerExceptions.OfType<ScenarioLimitException>().FirstOrDefault() is { } limit)
                    {
                        // A simultaneous ordinary failure must never make a host limit retryable.
                        throw limit;
                    }
                }
                break;
        }
        node.PublishOutputs(node.Output, phase.Graph.Targets, started);

        async Task<object?> CallAsync(int index, object? argument, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (phase.Depth >= 64) throw new ScenarioLimitException(Lang.Get("lang.kitopia.flow.callDepth"));
            (phase.Root ?? phase).EnterBody();
            var name = (string)node.Input[index].RuntimeValue!;
            var component = phase.Functions[name];
            // Bound synchronous stack growth and let both parallel branches start even for CPU-only graphs.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            ct.ThrowIfCancellationRequested();
            using var frame = new CustomScenario(this, node, name);
            ScenarioGraph.CopyGraph(phase.Program, frame, null, component);
            var entry = frame.Nodes.OfType<ScenarioMethodNode>().Single(n => n.ScenarioMethod?.Type == ScenarioMethodType.Function);
            var graph = new ScenarioGraph(frame.Connections);
            var scope = new ExecutionPhase(phase, graph, frame.GetIterationOwners(graph)!, argument, kind == ScenarioMethodType.ParallelCall);
            try
            {
                var completed = await frame.ExecuteBranchAsync(entry, inputs, ct, null, scope, null).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!completed.Any(n => n is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.FunctionReturn }))
                    throw new InvalidOperationException(Lang.Get("lang.kitopia.flow.missingReturn"));
                if (ScenarioData.Images(scope.Result).Any())
                    throw new InvalidOperationException(Lang.Get("lang.kitopia.flow.imageScope"));
                return scope.Result;
            }
            finally { frame.ReleaseRunImages(null); }
        }
    }
}
