using System.Text.Json;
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
    internal string Name { get; }
    internal string Status { get; private set; } = "running";
    internal bool Finished => _completion.IsCompleted;

    internal ScenarioRun(Scenario scenario, IServiceProvider services, JsonElement? inputs, Action checkVersion)
    {
        Name = scenario.Name;
        _completion = ExecuteAsync(scenario, services, inputs, checkVersion);
    }

    private async Task ExecuteAsync(Scenario scenario, IServiceProvider services, JsonElement? inputs, Action checkVersion)
    {
        Task? execution = null;
        Task Start(IReadOnlyDictionary<string, object?> values)
        {
            // A local file/screenshot picker may have been open since approval.
            checkVersion();
            return execution = scenario.RunAsync(values, _stop.Token);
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
            Status = "completed";
        }
        catch (OperationCanceledException) { Status = "cancelled"; }
        catch (Exception) { Status = "failed"; }

        // Do not return live ports: a later manual or trigger run can overwrite them.
        if (execution == null || !scenario.IsLatestRun(execution)) return;
        var nodes = scenario.Nodes.Take(64).Select((node, index) => new
        {
            index, status = node.Status.ToString(), error = node.RunError != null,
            outputs = (node as ScenarioMethodNode)?.Output.Take(8).Select(p => p.Preview?.Summary).ToArray()
        }).ToArray();
        if (scenario.IsLatestRun(execution)) _result = nodes;
    }

    internal object Result() => Finished ? new { Status, nodes = _result } : throw new McpException("RUN_IN_PROGRESS");

    internal void Stop() => _stop.Cancel();

    public void Dispose()
    {
        if (!Finished) Stop();
        _stop.Dispose();
    }
}
