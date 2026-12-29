using System.Diagnostics;
using System.Runtime.CompilerServices;
using Kitopia.Feature.Localization;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario;

public enum ScenarioDebugAction { Continue, Step, InspectResult }

internal sealed class ScenarioDebugger(Func<Task>? onPauseCanceled = null)
{
    private sealed record Stop(CustomScenario Frame, ScenarioNodeBase Node, bool Completed,
        IReadOnlyDictionary<string, CustomScenarioValue>? Inputs, object? Previous)
    {
        internal TaskCompletionSource<ScenarioDebugAction> Resume { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Parallel calls can reach breakpoints together, but the editor has a single active stop.
    private readonly SemaphoreSlim _stop = new(1, 1);
    private readonly Dictionary<ScenarioNodeBase, long> _visits = [];
    // Remember protected objects even when a producing loop resets or a function frame exits.
    private readonly ConditionalWeakTable<object, object> _protected = new();
    // A frame executes sequentially. Parallel branches and recursive calls own different frames.
    // Retain two completions for result stops, not an unbounded trace or references to exited frames.
    internal sealed class History
    {
        internal readonly record struct Output(ConnectorItem Port, object? Value, ScenarioPreview? Published,
            bool Hidden, bool Skipped, bool Changed, object? Before);

        internal List<Output> Last = [];
        internal List<Output> Prior = [];
        internal readonly Dictionary<CustomScenarioValue, (object? Before, ScenarioMethodNode Writer)> BeforeWrites = [];
        private readonly Dictionary<ConnectorItem, object?> _scalars = [];

        internal static bool IsScalar(object? value) => value is null or string or decimal or System.Numerics.BigInteger
            or DateTime or DateTimeOffset or TimeSpan or Enum or Avalonia.Media.Color || value.GetType().IsPrimitive;

        internal void Complete(ScenarioMethodNode node, int bodyPorts)
        {
            (Prior, Last) = (Last, Prior);
            Last.Clear();
            var skippedBody = bodyPorts > 1 && node.Output[bodyPorts - 1].RuntimeValue is not int;
            foreach (var port in node.Output)
            {
                if (port.InputObject.SerializeType == typeof(NodeConnectorClass)) continue;
                var value = port.RuntimeValue;
                var skipped = port.IsNotUsed || skippedBody && node.Output.IndexOf(port) < bodyPorts;
                object? before = null;
                var changed = false;
                // Never invoke plugin equality or hold older image/collection graphs for comparisons.
                if (!skipped && !port.HidePreview && IsScalar(value))
                {
                    changed = _scalars.TryGetValue(port, out before) && !Equals(before, value);
                    _scalars[port] = value;
                }
                else _scalars.Remove(port);
                Last.Add(new(port, value, port.Preview, port.HidePreview, skipped, changed, before));
            }
        }
    }

    private readonly ConditionalWeakTable<CustomScenario, History> _history = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private volatile bool _pauseRequested;
    private volatile Stop? _current;
    private long _completed;

    // An explicit set belongs to this run; null uses the editor's live breakpoint flags.
    internal IReadOnlySet<ScenarioNodeBase>? Breakpoints { get; set; }
    internal event Action<ScenarioNodeBase>? Paused;
    internal bool IsPaused => _current is { Resume.Task.IsCompleted: false };
    internal bool IsResult => _current is { Completed: true };

    internal Task RunAsync(CustomScenario scenario, IReadOnlyDictionary<string, object?> inputs, CancellationToken token)
    {
        scenario.Debugger = this;
        try { return scenario.RunAsync(inputs, token); }
        finally { scenario.Debugger = null; }
    }

    internal void Pause() => _pauseRequested = true;
    internal void RecordCompletion(CustomScenario frame, ScenarioNodeBase node, object? previous)
    {
        Interlocked.Increment(ref _completed);
        if (node is not ScenarioMethodNode method) return;
        foreach (var port in method.Output)
            if (port.HidePreview && port.RuntimeValue is { } value) _protected.TryAdd(value, this);
        if (method.ScenarioMethod is not { } write) return;
        var history = _history.GetOrCreateValue(frame);
        history.Complete(method, write.BodyPorts);
        if (write.ValueName is { } name && write.Type is ScenarioMethodType.VariableSet or ScenarioMethodType.TempVariableSet)
        {
            var variables = write.Type == ScenarioMethodType.VariableSet ? frame.RunValues : frame.RunTempValue;
            if (variables.TryGetValue(name, out var variable))
            {
                var first = history.BeforeWrites.TryGetValue(variable, out var earlier) ? earlier.Before : previous;
                history.BeforeWrites[variable] = (first, method);
            }
        }
    }
    // A function return or variable can forward a protected value to an ordinary output.
    internal string? ResultSummary(ConnectorItem port)
    {
        if (port.Preview is not { } preview) return null;
        if (port.HidePreview || port.RuntimeValue is { } value && _protected.TryGetValue(value, out _)) return "••••";
        return preview.Summary;
    }

    internal void Resume(ScenarioDebugAction action) => _current?.Resume.TrySetResult(action);

    // Keep the request with this invocation, even through recursion and parallel breakpoints.
    internal async Task<bool> PauseAtNodeAsync(ScenarioNodeBase node, CustomScenario scenario, CancellationToken token,
        IReadOnlyDictionary<string, CustomScenarioValue>? inputs = null, bool completed = false, object? previous = null)
    {
        token.ThrowIfCancellationRequested();
        await _stop.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var canvasNode = node.DebugSource ?? node;
            if (!completed)
            {
                _visits[canvasNode] = _visits.GetValueOrDefault(canvasNode) + 1;
                if (!_pauseRequested && !(Breakpoints?.Contains(canvasNode) ??
                    (canvasNode.HasBreakpoint && !canvasNode.BreakpointDisabled))) return false;
            }
            _pauseRequested = false;
            var stop = new Stop(scenario, node, completed, inputs, previous);
            _current = stop;
            Paused?.Invoke(canvasNode);
            var action = await stop.Resume.Task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // Keep committed writes through inspection and the following pre-execution stop.
            if (!completed && _history.TryGetValue(scenario, out var history)) history.BeforeWrites.Clear();
            if (action == ScenarioDebugAction.Step) _pauseRequested = true;
            return action == ScenarioDebugAction.InspectResult;
        }
        catch (OperationCanceledException) when (_current != null && onPauseCanceled != null)
        {
            // WaitUntil can continue down its timeout branch. Clear this stop before releasing the gate.
            _current = null;
            await onPauseCanceled().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _current = null;
            _stop.Release();
        }
    }

    internal IEnumerable<string> Frames()
    {
        for (var frame = _current?.Frame; frame != null; frame = frame.DebugCaller)
            yield return frame.DebugFunction ?? Lang.Get("lang.kitopia.editor.debug_main");
    }

    internal ScenarioInspection? Watch(bool showText, int depth = 0)
    {
        if (_current is not { Resume.Task.IsCompleted: false } stop) return null;
        var frame = stop.Frame;
        var node = stop.Node;
        for (var i = 0; i < depth; i++)
        {
            if (frame.DebugCaller == null || frame.DebugCallSite == null) return null;
            node = frame.DebugCallSite;
            frame = frame.DebugCaller;
        }
        return new ScenarioInspection(frame, node, depth == 0 && stop.Completed, stop.Inputs, stop.Previous,
            showText, _visits.GetValueOrDefault(node.DebugSource ?? node), Interlocked.Read(ref _completed), _clock.Elapsed,
            _protected, _history.GetOrCreateValue(frame));
    }
}
