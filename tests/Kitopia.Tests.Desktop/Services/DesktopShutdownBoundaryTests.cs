using System.IO.Pipes;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Startup;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using DesktopProgram = Kitopia.Desktop.Program;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class DesktopShutdownBoundaryTests
{
    [TestMethod]
    public async Task ShutdownTrigger_SkipsDirtyEditorAndBusyRun_ThenHonorsLocalQuotaAndIgnoresNestedRestart()
    {
        const string trigger = "Kitopia_SoftwareShutdown";
        var previous = ServiceManager.Services;
        var configs = ConfigManger.Configs;
        var editor = new EditorState();
        using var services = new ServiceCollection().AddSingleton<IActionRegistry, ActionRegistry>()
            .AddSingleton<IDesktopLifetime, DesktopLifetime>()
            .AddSingleton<ITaskEditorOpenService>(editor).BuildServiceProvider();
        var lifetime = (DesktopLifetime)services.GetRequiredService<IDesktopLifetime>();
        var action = new NestedRestart(lifetime);
        using var registration = services.GetRequiredService<IActionRegistry>().Register(action);
        await using var graph = ScenarioGraphEditing.Create();
        try
        {
            ServiceManager.Services = services;
            ConfigManger.Configs = new() { ["KitopiaConfig"] = new KitopiaConfig { scenarioIterationQuota = 1 } };
            var repeat = new ScenarioMethod(ScenarioMethodType.Repeat).GenerateNode();
            repeat.Input[1].InputObject.Value = 3;
            var call = ScenarioMethod.CreateActionNode(action);
            graph.Nodes.Add(repeat);
            graph.Nodes.Add(call);
            graph.Connections.Add(new ConnectionItem
                { Source = ((ScenarioMethodNode)graph.Nodes[0]).Output[0], Target = repeat.Input[0] });
            graph.Connections.Add(new ConnectionItem { Source = repeat.Output[0], Target = call.Input[0] });
            graph.AutoTriggers.Add(trigger);
            graph.AutoTriggers.Add("Kitopia_SoftwareStarted");
            Assert.IsTrue(graph.VerifyGraph(), graph.InitError);
            graph.CommitTriggers(DateTimeOffset.UtcNow);
            editor.Dirty = true;
            Assert.IsNull(graph.RunTrigger(trigger));
            editor.Dirty = false;
            graph.IsRunning = true;
            Assert.IsNull(graph.RunTrigger(trigger));
            graph.IsRunning = false;
            Assert.AreEqual(default, graph.LastRun);

            // No shell is registered: a nested restart must return without launching or waiting on the outer exit.
            await lifetime.StopServicesAsync();
            Assert.IsNull(graph.RunTrigger("Kitopia_SoftwareStarted"));
            await Assert.ThrowsAsync<OperationCanceledException>(() => graph.RunAsync());
            Assert.AreEqual(default, graph.LastRun);
            var run = graph.RunTrigger(trigger);
            Assert.IsNotNull(run);
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, action.Returned);
            Assert.AreEqual(NodeStatus.Error, repeat.Status);
            Assert.IsFalse(graph.IsRunning);
        }
        finally
        {
            try { graph.DeleteLocalState(); }
            finally
            {
                ConfigManger.Configs = configs;
                ServiceManager.Services = previous;
            }
        }
    }

    [TestMethod]
    public async Task Restart_OwnerDisconnectsBeforeCommit_ReplacementDoesNotStart()
    {
        var id = Guid.NewGuid();
        Task replacement;
        using (var server = new NamedPipeServerStream($"Kitopia.Restart.{id:N}", PipeDirection.Out, 1,
                   PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            replacement = DesktopProgram.WaitForPreviousInstanceAsync($"--restart-after={id:N}");
            await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        await Assert.ThrowsAsync<IOException>(() => replacement.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class NestedRestart(DesktopLifetime lifetime) : IAction
    {
        public int Returned { get; private set; }
        public ActionDefinition Definition { get; } = new()
        {
            Id = "test/nested-restart", Name = "Nested restart", Description = "", Category = "Test",
            IconSymbol = 1, Order = 1, Surfaces = ActionSurface.Scenario
        };

        public async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            await lifetime.RestartAsync();
            Returned++;
        }
    }

    private sealed class EditorState : ITaskEditorOpenService
    {
        public bool Dirty { get; set; }
        public bool IsEditing(Scenario scenario, bool modifiedOnly = false) => !modifiedOnly || Dirty;
        public void Open() => throw new NotSupportedException();
        public void Open(Scenario name) => throw new NotSupportedException();
        public void Preview(string draftId, Func<Scenario> snapshot, bool open) => throw new NotSupportedException();
        public void ClosePreview(string draftId) => throw new NotSupportedException();
    }
}
