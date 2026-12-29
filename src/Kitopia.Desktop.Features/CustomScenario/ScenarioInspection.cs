using System.Runtime.CompilerServices;
using Kitopia.Feature.Localization;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario;

public sealed record DebugValue(string Name, Type Type, ScenarioPreview Preview, string? Source = null, ScenarioPreview? Before = null)
{
    public bool Changed => Before != null;
    public string? Change => Before == null ? null : Lang.Format("lang.kitopia.editor.debug_change", Before.Summary, Preview.Summary);
    public string TypeName => Type.IsGenericType
        ? $"{Type.Name.Split('`')[0]}<{string.Join(", ", Type.GenericTypeArguments.Select(t => t.Name))}>"
        : Type.Name;
}

public sealed record DebugGroup(string Title, IReadOnlyList<DebugValue> Values);

// One inspection belongs to one paused frame and one disclosure choice. Off-node ports are lazy.
public sealed class ScenarioInspection
{
    private readonly CustomScenario _frame;
    private readonly ScenarioNodeBase _node;
    private readonly bool _completed;
    private readonly bool _showText;
    private readonly ConditionalWeakTable<object, object> _protected;
    private readonly HashSet<string> _secrets = new(StringComparer.Ordinal);
    private readonly Dictionary<ConnectorItem, DebugValue> _ports = [];
    private readonly Dictionary<ConnectorItem, ConnectorItem> _sources = [];
    private readonly List<DebugGroup> _groups = [];
    public IReadOnlyList<DebugGroup> Groups => _groups;
    public ScenarioNodeBase CanvasNode => _node.DebugSource ?? _node;
    public string Location { get; }
    public string Statistics { get; }
    public string Visit { get; }
    public string? Iteration { get; }
    public bool Empty => _groups.Count == 0;

    internal ScenarioInspection(CustomScenario frame, ScenarioNodeBase node, bool completed,
        IReadOnlyDictionary<string, CustomScenarioValue>? inputs, object? previous, bool showText,
        long visits, long count, TimeSpan elapsed, ConditionalWeakTable<object, object> protectedValues,
        ScenarioDebugger.History history)
    {
        _protected = protectedValues;
        _frame = frame;
        _node = node;
        _completed = completed;
        _showText = showText;
        Location = Lang.Format(completed ? "lang.kitopia.editor.debug_after" : node.Status == NodeStatus.Running
            ? "lang.kitopia.editor.debug_active" : "lang.kitopia.editor.debug_before", Lang.Get(node.Title ?? ""));
        Statistics = Lang.Format("lang.kitopia.editor.debug_stats", count, elapsed.TotalSeconds);
        Visit = Lang.Format("lang.kitopia.editor.debug_visit", visits);
        if (completed && node is ScenarioMethodNode timed)
            Visit += " · " + Lang.Format("lang.kitopia.editor.debug_duration", timed.InvokeTime.TotalMilliseconds);
        foreach (var edge in frame.Connections) _sources.TryAdd(edge.Target, edge.Source);
        // Caller outputs can feed function arguments without traversing a wire in this frame.
        for (var scope = frame; scope != null; scope = scope.DebugCaller)
        {
            foreach (var method in scope.Nodes.OfType<ScenarioMethodNode>())
            {
                foreach (var port in method.Output)
                    if (port.HidePreview && port.RuntimeValue is { } secret)
                    {
                        _protected.TryAdd(secret, secret);
                        if (secret is string text) _secrets.Add(text);
                    }
                if (method.Status == NodeStatus.Running && method.ScenarioMethod is { BodyPorts: > 1 } loop &&
                    method.Output[loop.BodyPorts - 1].RuntimeValue is int index)
                {
                    var progress = Lang.Format("lang.kitopia.editor.debug_iteration", Lang.Get(method.Title ?? loop.MethodTitle),
                        loop.Type == ScenarioMethodType.Try ? index : index + 1);
                    Iteration = Iteration == null ? progress : $"{Iteration} · {progress}";
                }
            }
        }

        // Historical values are distinct from live ports: loop reset may have already cleared the latter.
        var last = completed ? history.Prior : history.Last;
        if (last.Count > 0)
        {
            var source = last[0].Port.Source;
            var title = Lang.Format("lang.kitopia.editor.debug_previous", Lang.Get(source.Title ?? ""));
            _groups.Add(new(title, last.Select(Observed).ToArray()));
        }
        if (completed)
            foreach (var output in history.Last)
                if (output.Port.Source == node && output.Changed) _ports[output.Port] = Observed(output);

        DebugValue Observed(ScenarioDebugger.History.Output output)
        {
            var port = output.Port;
            var preview = output.Skipped ? new ScenarioPreview(Lang.Get("lang.kitopia.editor.debug_skipped")) :
                output.Hidden ? new ScenarioPreview("••••") : Inspect(output.Value, output.Published);
            return new(Label(port), output.Value?.GetType() ?? port.EffectiveType, preview,
                Before: output.Changed ? Inspect(output.Before) : null);
        }

        var changes = new List<DebugValue>();
        var temporary = Variables(frame.RunTempValue, "temporary");
        var stored = Variables(frame.RunValues, "stored");
        Add("debug_changes", changes);
        if (node is ScenarioMethodNode current)
        {
            var method = current.ScenarioMethod;
            var variables = method?.Type switch
            {
                ScenarioMethodType.VariableGet or ScenarioMethodType.VariableSet => frame.RunValues,
                ScenarioMethodType.TempVariableGet or ScenarioMethodType.TempVariableSet => frame.RunTempValue,
                ScenarioMethodType.InputVariableGet => inputs,
                _ => null
            };
            if (variables != null && method?.ValueName is { } name && variables.TryGetValue(name, out var variable))
            {
                if (method.Type is ScenarioMethodType.VariableSet or ScenarioMethodType.TempVariableSet)
                {
                    var before = completed ? previous : variable.Value;
                    var after = completed ? variable.Value : current.Input[1].RuntimeValue;
                    var old = Inspect(before);
                    Add(completed ? "debug_written" : "debug_before_write", [
                        new(Lang.Get("lang.kitopia.editor.debug_old"), variable.SerializeType, old),
                        new(name, variable.SerializeType, completed ? Inspect(after) : Port(current.Input[1]).Preview,
                            Before: completed && Different(before, after) ? old : null)]);
                }
                else Add("debug_read", [new(name, variable.SerializeType, Inspect(variable.Value))]);
            }
            Add("debug_inputs", current.Input.Where(IsData).Select(Port).ToArray());
            Add("debug_outputs", current.Output.Where(IsData).Select(Port).ToArray());
        }
        else if (node is KnotNodeViewModel { Connector: { } connector }) Add("debug_inputs", [Port(connector)]);
        Add("temporary", temporary);
        Add("stored", stored);

        List<DebugValue> Variables(IEnumerable<KeyValuePair<string, CustomScenarioValue>> variables, string scope)
        {
            var unchanged = new List<DebugValue>();
            foreach (var (name, variable) in variables)
            {
                if (history.BeforeWrites.TryGetValue(variable, out var write) && Different(write.Before, variable.Value))
                {
                    // The result stop already has a dedicated group for this assignment.
                    if (completed && write.Writer == node) continue;
                    var source = $"{Lang.Get("lang.kitopia.editor." + scope)} · {Lang.Get(write.Writer.Title ?? "")}";
                    changes.Add(new(name, variable.SerializeType, Inspect(variable.Value), source, Inspect(write.Before)));
                }
                else unchanged.Add(new(name, variable.SerializeType, Inspect(variable.Value)));
            }
            return unchanged;
        }
        static bool Different(object? before, object? after) => !ReferenceEquals(before, after) &&
            (!ScenarioDebugger.History.IsScalar(before) || !Equals(before, after));
        void Add(string label, IReadOnlyList<DebugValue> values)
        {
            if (values.Count != 0) _groups.Add(new(Lang.Get("lang.kitopia.editor." + label), values));
        }
    }

    private static bool IsData(ConnectorItem port) => port.InputObject.SerializeType != typeof(NodeConnectorClass);

    private ScenarioPreview Inspect(object? value, ScenarioPreview? preview = null)
    {
        try { return ScenarioPreview.Inspect(value, preview, _showText, IsProtected); }
        catch (Exception ex)
        {
            // A disposed plugin value must not prevent resuming a breakpoint.
            Serilog.Log.Debug(ex, "Scenario inspection unavailable");
            return new("—");
        }
    }

    private bool IsProtected(object value) => _protected.TryGetValue(value, out _) || value is string text && _secrets.Contains(text);

    public ScenarioPreview? Pinned(ScenarioMethodNode canvas)
    {
        var method = _frame.DebugCaller == null ? canvas : _frame.Nodes.OfType<ScenarioMethodNode>().FirstOrDefault(n => n.DebugSource == canvas);
        if (method == null) return null;
        var port = method.PreviewPort ?? method.Output.FirstOrDefault(IsData);
        return port == null ? null : Port(port).Preview;
    }

    public DebugValue Port(ConnectorItem canvas)
    {
        var port = canvas;
        if (_frame.DebugCaller != null && canvas.Source.DebugSource == null)
        {
            var local = _frame.Nodes.FirstOrDefault(n => n.DebugSource == canvas.Source);
            if (local is ScenarioMethodNode copy && canvas.Source is ScenarioMethodNode original)
            {
                var index = original.Input.IndexOf(canvas);
                port = index >= 0 ? copy.Input[index] : copy.Output[original.Output.IndexOf(canvas)];
            }
            else if (local is KnotNodeViewModel { Connector: { } connector }) port = connector;
            else return new(Label(canvas), canvas.EffectiveType, new(Lang.Get("lang.kitopia.editor.debug_outside")));
        }
        if (_ports.TryGetValue(port, out var existing)) return existing;
        var source = _sources.GetValueOrDefault(port);
        var origin = source == null ? null : $"{Lang.Get(source.Source.Title ?? "")} → {Label(source)}";
        var output = port.ConnectorType == ConnectorType.Output;
        var producer = output ? port : source;
        while (producer?.Source is KnotNodeViewModel && _sources.TryGetValue(producer, out var upstream)) producer = upstream;
        var body = producer?.Source is ScenarioMethodNode { ScenarioMethod.BodyPorts: > 1 } loop &&
            loop.Output.IndexOf(producer) < loop.ScenarioMethod.BodyPorts ? loop : null;
        var entered = body?.ScenarioMethod is { } method && body.Output[method.BodyPorts - 1].RuntimeValue is int;
        var ready = producer == null ? IsData(port) || port.Source.Status == NodeStatus.Verified || port.Source == _node :
            producer.Source.Status == NodeStatus.Verified || body?.Status == NodeStatus.Running && entered;
        if (!_completed && port.Source == _node && output && _node.Status != NodeStatus.Running) ready = false;
        if (port.Source == _node && !output && _node is ScenarioMethodNode
            { ScenarioMethod.Type: ScenarioMethodType.While or ScenarioMethodType.WaitUntil } poll && port == poll.Input[1])
            ready = _completed;
        var status = producer?.Source.Status == NodeStatus.Error ? "debug_failed" :
            !ready ? "debug_pending" : producer?.IsNotUsed == true || body != null && !entered ? "debug_skipped" :
            !IsData(port) ? "debug_taken" : null;
        var preview = status != null ? new ScenarioPreview(Lang.Get("lang.kitopia.editor." + status)) :
            port.HidePreview || producer?.HidePreview == true ? new ScenarioPreview("••••") : Inspect(port.RuntimeValue, port.Preview);
        var type = ready && IsData(port) ? port.RuntimeValue?.GetType() ?? port.EffectiveType : port.EffectiveType;
        return _ports[port] = new(Label(port), type, preview, origin);
    }

    private static string Label(ConnectorItem port) => string.IsNullOrWhiteSpace(port.Title)
        ? port.BindingName ?? "—" : Lang.Get(port.Title);
}
