using System.Reflection;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Startup;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using DesktopProgram = Kitopia.Desktop.Program;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class DesktopLifetimeTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(0, true)]
    [DataRow(1, false)]
    public Task StopServices_ShutdownRunsOnceBeforeSave_UnlessStartupFailed(int exitCode, bool timeout) =>
        HeadlessTest.RunAsync(async () =>
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var shutdown = typeof(PluginManager).GetField("_shutdown", flags)!;
            var host = typeof(PluginManager).GetField("_hostServices", flags)!;
            var previousHost = host.GetValue(null);
            var previous = ServiceManager.Services;
            Assert.IsNull(shutdown.GetValue(null));
            Assert.IsEmpty(PluginManager.GetEnablePlugins());
            Assert.IsEmpty(CustomScenarioManger.CustomScenarios);
            var probe = new ShutdownProbe();
            using var services = new ServiceCollection().AddSingleton<IActionRegistry, ActionRegistry>()
                .AddSingleton<IPluginManger, PluginMangerService>().AddSingleton<IConfigService>(probe)
                .AddSingleton<INotificationLifecycle>(probe).BuildServiceProvider();
            using var registration = services.GetRequiredService<IActionRegistry>().Register(probe);
            var lifetime = new DesktopLifetime(services);
            var graphs = Enumerable.Range(0, 3).Select(_ => ScenarioGraphEditing.Create()).ToArray();
            Task? stopping = null;
            try
            {
                ServiceManager.Services = services;
                foreach (var graph in graphs)
                {
                    // Tick would invoke the probe repeatedly if shutdown used an ordinary run.
                    foreach (var root in graph.Nodes.Take(2).Cast<ScenarioMethodNode>().ToArray())
                    {
                        var call = ScenarioMethod.CreateActionNode(probe);
                        graph.Nodes.Add(call);
                        graph.Connections.Add(new ConnectionItem { Source = root.Output[0], Target = call.Input[0] });
                    }
                    graph.AutoTriggers.Add("Kitopia_SoftwareShutdown");
                    Assert.IsTrue(graph.VerifyGraph(), graph.InitError);
                    if (graph != graphs[^1]) graph.CommitTriggers(DateTimeOffset.UtcNow);
                    CustomScenarioManger.CustomScenarios.Add(graph);
                }

                var budget = timeout ? TimeSpan.FromSeconds(2) : Guard;
                stopping = Task.Run(() => lifetime.StopServicesAsync(exitCode, budget));
                if (exitCode == 0)
                {
                    await probe.BothStarted.Task.WaitAsync(Guard);
                    var duplicate = PluginManager.ShutdownAsync(budget);
                    Assert.AreSame(duplicate, PluginManager.ShutdownAsync());
                    if (timeout)
                    {
                        // Both runs must receive cancellation even if the first is still draining.
                        await probe.BothCanceled.Task.WaitAsync(Guard);
                    }
                    Assert.IsFalse(duplicate.IsCompleted);
                    Assert.IsFalse(stopping.IsCompleted);
                    Assert.IsEmpty(probe.Steps);
                    probe.Release.TrySetResult();
                }
                await stopping.WaitAsync(Guard);
                Assert.AreEqual(exitCode == 0 ? 2 : 0, probe.Started);
                Assert.AreEqual(timeout ? 2 : 0, probe.Canceled);
                Assert.AreEqual(default, graphs[^1].LastRun);
                Assert.IsTrue(graphs.All(graph => !graph.IsRunning));
                Assert.IsEmpty(CustomScenarioManger.CustomScenarios);
                CollectionAssert.AreEqual(new[] { $"save:{probe.Started}", "notifications" }, probe.Steps);
            }
            finally
            {
                probe.Release.TrySetResult();
                try
                {
                    if (stopping != null) await stopping.WaitAsync(Guard);
                    foreach (var graph in graphs)
                    {
                        CustomScenarioManger.CustomScenarios.Remove(graph);
                        await graph.DisposeAsync();
                        graph.DeleteLocalState();
                    }
                }
                finally
                {
                    host.SetValue(null, previousHost);
                    shutdown.SetValue(null, null);
                    ServiceManager.Services = previous;
                }
            }
        });

    private sealed class ShutdownProbe : IAction, IConfigService, INotificationLifecycle
    {
        public ActionDefinition Definition { get; } = new()
        {
            Id = "test/shutdown", Name = "Shutdown", Description = "", Category = "Test", IconSymbol = 1,
            Order = 1, Surfaces = ActionSurface.Scenario
        };
        public readonly TaskCompletionSource BothStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource BothCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Steps = [];
        public int Started;
        public int Canceled;
        private int _finished;

        public async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref Started) == 2) BothStarted.SetResult();
            try { await Release.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException)
            {
                if (Interlocked.Increment(ref Canceled) == 2) BothCanceled.SetResult();
                await Release.Task;
                throw;
            }
            finally { Interlocked.Increment(ref _finished); }
        }

        public void Save() => Steps.Add($"save:{_finished}");
        public void Initialize() { }
        public void Shutdown() => Steps.Add("notifications");
    }

    [TestMethod]
    public void RestartArguments_OnlyDotnetHostNeedsTheQuotedEntryAssembly()
    {
        var id = Guid.NewGuid();
        var argument = $"--restart-after={id:N}";
        Assert.AreEqual(argument, DesktopProgram.RestartArguments("Kitopia.Desktop.exe", id));
        Assert.AreEqual($"\"{typeof(DesktopProgram).Assembly.Location}\" {argument}",
            DesktopProgram.RestartArguments("dotnet", id));
    }

    [TestMethod]
    public async Task Restart_ConnectedReplacement_WaitsBeyondConnectDeadlineUntilOwnerReleasesPipe()
    {
        Task? replacement = null;
        var shell = new LaunchShell(arguments => replacement =
            DesktopProgram.WaitForPreviousInstanceAsync(arguments[(arguments.LastIndexOf(' ') + 1)..]));
        var timeout = TimeSpan.FromSeconds(2);
        using (await DesktopProgram.StartReplacementAsync(shell, timeout))
        {
            Assert.IsNotNull(replacement);
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => replacement.WaitAsync(timeout + TimeSpan.FromMilliseconds(100)));
        }
        await replacement.WaitAsync(Guard);
    }

    [TestMethod]
    public async Task Restart_NoChildOrUnrelatedPid_DoesNotCommitShutdown()
    {
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            DesktopProgram.StartReplacementAsync(new LaunchShell(_ => { }), TimeSpan.FromMilliseconds(100)));
        await Assert.ThrowsExactlyAsync<FormatException>(() =>
            DesktopProgram.WaitForPreviousInstanceAsync("--restart-after=123"));
    }

    [TestMethod]
    public async Task Restart_LaunchFails_KeepsCurrentInstanceAndAllowsRetry()
    {
        var attempts = 0;
        using var services = new ServiceCollection().AddSingleton<IDesktopShell>(new LaunchShell(_ =>
        {
            attempts++;
            throw new IOException("Launch failed");
        })).BuildServiceProvider();
        var lifetime = new DesktopLifetime(services);
        await lifetime.RestartAsync();
        await lifetime.RestartAsync();
        Assert.IsFalse(lifetime.Stopping.IsCancellationRequested);
        Assert.AreEqual(2, attempts);
    }

    private sealed class LaunchShell(Action<string> launch) : IDesktopShell
    {
        public void LaunchExecutable(string path, string arguments, string? workingDirectory = null) => launch(arguments);
        public void Open(string path, string? arguments = "", string? workingDirectory = "") => throw new NotSupportedException();
        public void RunAsAdmin(string path, string arguments = "") => throw new NotSupportedException();
        public void OpenFolderAndSelect(string path) => throw new NotSupportedException();
    }
}
