using System.Text.Json;
using Avalonia.Threading;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Plugin;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace Kitopia.Desktop.Features.Mcp;

internal sealed class ScenarioRun : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _completion;
    private object? _result;
    private ScenarioDebugger? _debugger;
    private Dictionary<string, ScenarioNodeBase>? _nodes;
    private string? _stopId;
    private string _status = "running";
    internal string Name { get; }
    internal bool Finished => _completion.IsCompleted;

    internal ScenarioRun(Scenario scenario, IServiceProvider services, JsonElement? inputs, Action checkVersion,
        string[]? breakpoints)
    {
        Name = scenario.Name;
        if (breakpoints != null)
        {
            _nodes = ScenarioDraft.Index(scenario);
            // Cancellation (including a WaitUntil timeout) must let a UI-thread watch finish
            // before the engine releases this frame or publishes the next stop.
            _debugger = new ScenarioDebugger(async () =>
                await Dispatcher.UIThread.InvokeAsync(() => { _stopId = null; }));
            _debugger.Paused += _ => Dispatcher.UIThread.Post(() => _stopId = Guid.NewGuid().ToString("N"));
            _debugger.Breakpoints = ResolveBreakpoints(breakpoints);
            if (breakpoints.Length == 0) _debugger.Pause();
        }
        _completion = ExecuteAsync(scenario, services, inputs, checkVersion);
    }

    private HashSet<ScenarioNodeBase> ResolveBreakpoints(string[] ids)
    {
        if (ids.Length > 512) throw new McpException("BREAKPOINT_LIMIT");
        var nodes = new HashSet<ScenarioNodeBase>();
        foreach (var id in ids)
        {
            if (id == null || !_nodes!.TryGetValue(id, out var node))
                throw new McpException("UNKNOWN_BREAKPOINT: use saved scenario_get node ids");
            nodes.Add(node);
        }
        return nodes;
    }

    internal object State(string? runId = null)
    {
        var stopId = _debugger?.IsPaused == true ? _stopId : null;
        return new { runId, status = stopId == null ? _status : "paused", stopId };
    }

    internal void CheckDebugState(string action, string? stopId)
    {
        if (_debugger == null || _stop.IsCancellationRequested) throw new McpException("NO_ACTIVE_DEBUG_RUN");
        if (action == "pause")
        {
            if (_debugger.IsPaused) throw new McpException("ALREADY_PAUSED");
            return;
        }
        if (stopId == null || _stopId != stopId || !_debugger.IsPaused)
            throw new McpException("STALE_STOP: use stopId from paused status");
        if (action == "inspectResult" && _debugger.IsResult) throw new McpException("ALREADY_AT_RESULT");
    }

    internal object Debug(string action, string? stopId, string[]? breakpoints, int frame, bool showText,
        ScenarioTools.WatchText? text, int valueOffset)
    {
        CheckDebugState(action, stopId);
        var debugger = _debugger!;
        switch (action)
        {
            case "pause": debugger.Pause(); break;
            case "breakpoints": debugger.Breakpoints = ResolveBreakpoints(breakpoints!); break;
            case "watch":
                var watch = debugger.Watch(showText, frame) ?? throw new McpException("INVALID_FRAME_OR_STOP");
                var frames = text == null ? debugger.Frames().ToArray() : null;
                if (!debugger.IsPaused) throw new McpException("STALE_STOP");
                if (text != null)
                {
                    var value = watch.Groups.ElementAtOrDefault(text.Group)?.Values.ElementAtOrDefault(text.Index);
                    var preview = text.Before ? value?.Before : value?.Preview;
                    if (preview is not { IsText: true, CopyText: { } original }) throw new McpException("TEXT_UNAVAILABLE");
                    var offset = text.Offset;
                    if (offset > original.Length || offset > 0 && char.IsSurrogatePair(original, offset - 1))
                        throw new McpException("INVALID_TEXT_OFFSET");
                    var end = offset + Math.Min(text.Limit, original.Length - offset);
                    if (end > offset && char.IsSurrogatePair(original, end - 1)) end--;
                    return new
                    {
                        stopId, frame, text.Group, text.Index, text.Before, offset, total = original.Length,
                        text = original[offset..end], nextOffset = end < original.Length ? end : (int?)null
                    };
                }
                return new
                {
                    stopId, frame, frames, isResult = debugger.IsResult,
                    nodeId = _nodes!.First(p => p.Value == watch.CanvasNode).Key,
                    watch.Location, watch.Statistics, watch.Visit, watch.Iteration,
                    groups = watch.Groups.Select((group, groupIndex) => new
                    {
                        group = groupIndex, group.Title, total = group.Values.Count,
                        values = group.Values.Skip(valueOffset).Take(64).Select((value, index) => new
                        {
                            index = valueOffset + index, value.Name, value.TypeName, value.Source,
                            value.Preview.Summary, before = value.Before?.Summary,
                            textLength = value.Preview.IsText ? value.Preview.CopyText?.Length : null,
                            beforeTextLength = value.Before is { IsText: true } old ? old.CopyText?.Length : null
                        })
                    })
                };
            default:
                var command = action switch
                {
                    "step" => ScenarioDebugAction.Step,
                    "continue" => ScenarioDebugAction.Continue,
                    "inspectResult" => ScenarioDebugAction.InspectResult,
                    _ => throw new McpException("Unknown debug action")
                };
                _stopId = null;
                debugger.Resume(command);
                break;
        }
        return State();
    }

    private async Task ExecuteAsync(Scenario scenario, IServiceProvider services, JsonElement? inputs, Action checkVersion)
    {
        var debugger = _debugger;
        Task? execution = null;
        Task Start(IReadOnlyDictionary<string, object?> values)
        {
            // A local file/screenshot picker may have been open since approval.
            checkVersion();
            if (debugger == null) return execution = scenario.RunAsync(values, _stop.Token);
            execution = debugger.RunAsync(scenario, values, _stop.Token);
            scenario.IsRemoteDebugging = true;
            return execution;
        }
        try
        {
            if (inputs == null)
                await services.GetRequiredService<ActionRegistry>().RunScenarioManuallyAsync(scenario, _stop.Token, Start);
            else
            {
                var values = inputs.Value.EnumerateObject().ToDictionary(p => p.Name,
                    p => (object?)ScenarioGraphEditing.Literal(scenario.InputValue[p.Name].SerializeType, p.Value));
                await Start(values);
            }
            _status = "completed";
        }
        catch (OperationCanceledException) { _status = "cancelled"; }
        catch (Exception) { _status = "failed"; }
        finally
        {
            if (debugger != null && execution != null) scenario.IsRemoteDebugging = false;
            _debugger = null;
            _nodes = null;
            _stopId = null;
        }

        // Do not return live ports: a later manual or trigger run can overwrite them.
        if (execution == null || !scenario.IsLatestRun(execution)) return;
        var nodes = scenario.Nodes.Take(64).Select((node, index) => new
        {
            index, status = node.Status.ToString(), error = node.RunError != null,
            outputs = (node as ScenarioMethodNode)?.Output.Take(8)
                .Select(p => debugger == null ? p.Preview?.Summary : debugger.ResultSummary(p)).ToArray()
        }).ToArray();
        if (scenario.IsLatestRun(execution)) _result = nodes;
    }

    internal object Result() => Finished ? new { status = _status, nodes = _result } : throw new McpException("RUN_IN_PROGRESS");

    internal void Stop() => _stop.Cancel();

    public void Dispose()
    {
        if (!Finished) Stop();
        _stop.Dispose();
    }
}
