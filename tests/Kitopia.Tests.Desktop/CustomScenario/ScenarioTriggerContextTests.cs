using System.Diagnostics;
using System.Reflection;
using System.Text;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.PluginHost.Services;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioTriggerContextTests
{
    [TestMethod]
    public async Task RunExternal_ThenScheduleAndManualRun_OnlyPublishesCurrentEvent()
    {
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IPluginManger, PluginMangerService>()
            .AddSingleton(DispatchProxy.Create<PluginCore.Notifications.INotificationService, TriggerServices>()).BuildServiceProvider();
        ServiceManager.Services = services;
        try
        {
            using var graph = ScenarioGraphEditing.Create();
            var context = new ScenarioMethod(ScenarioMethodType.TriggerContext).GenerateNode();
            graph.Nodes.Add(context);
            Assert.IsTrue(TaskEditorViewModel.TryConnect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0],
                context.Input[0], null));
            var root = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
            var rule = "directory:" + root;
            var path = Path.Combine(root, "nested", "transient-event.txt");
            var due = new DateTimeOffset(2026, 5, 21, 8, 0, 0, TimeSpan.Zero);
            var actual = due.AddSeconds(17);
            graph.AutoTriggers.Add(rule);
            graph.AutoTriggers.Add("interval:1:0");
            graph.CommitTriggers(due.AddMinutes(-1));
            graph.AutoTriggers.Clear(); // Run the committed rules without writing a scenario to disk.

            var fileRun = graph.RunExternal(rule, new ScenarioRunInputs
            {
                TriggerKind = "directory", TriggerTime = due, Path = path, Change = WatcherChangeTypes.Renamed
            });
            Assert.IsNotNull(fileRun);
            await fileRun;
            Assert.AreEqual("directory", context.Output[1].RuntimeValue);
            Assert.AreEqual(path, context.Output[2].RuntimeValue);
            Assert.AreEqual(Path.GetDirectoryName(path), context.Output[3].RuntimeValue);
            Assert.AreEqual("Renamed", context.Output[4].RuntimeValue);
            Assert.AreEqual(due.ToLocalTime().ToString("O"), context.Output[5].RuntimeValue);
            Assert.IsEmpty(graph.Definition.Inputs);
            Assert.IsFalse(Encoding.UTF8.GetString(ScenarioDependencies.Serialize(graph)).Contains("transient-event.txt"));

            var scheduledRun = graph.RunScheduled(actual);
            Assert.IsNotNull(scheduledRun);
            await scheduledRun;
            Assert.AreEqual("schedule", context.Output[1].RuntimeValue);
            Assert.AreEqual("", context.Output[2].RuntimeValue);
            Assert.AreEqual(actual.ToLocalTime().ToString("O"), context.Output[5].RuntimeValue);
            Assert.AreEqual(due.ToLocalTime().ToString("O"), context.Output[9].RuntimeValue);

            await graph.RunAsync();
            CollectionAssert.AreEqual(new object[] { "", "", "", "", "", "", 0, "", "", (nint)0, 0, 0 },
                context.Output.Skip(1).Select(port => port.RuntimeValue).ToArray());
        }
        finally { ServiceManager.Services = previous; }
    }

    [TestMethod]
    public void PublishTriggerContext_UserInputsWithMatchingNames_AreNotTriggerMetadata()
    {
        using var graph = ScenarioGraphEditing.Create();
        graph.IsHaveInputValue = true;
        graph.InputValue.Add("triggerKind", new CustomScenarioValue(typeof(string), ""));
        graph.InputValue.Add("path", new CustomScenarioValue(typeof(string), ""));
        Assert.IsTrue(graph.TryCreateRunInputs(["file", "user.txt"], out var inputs));
        var context = new ScenarioMethod(ScenarioMethodType.TriggerContext).GenerateNode();
        Scenario.PublishTriggerContext(context, inputs);
        Assert.AreEqual("", context.Output[1].RuntimeValue);
        Assert.AreEqual("", context.Output[2].RuntimeValue);
        Assert.AreEqual("user.txt", inputs["path"].Value);
    }

    [TestMethod]
    public void IsProcessRunning_BaselineSkipsMetadata_StartCapturesMatchingProcess()
    {
        using var current = Process.GetCurrentProcess();
        Assert.IsTrue(ScenarioExternalTrigger.IsProcessRunning(current.ProcessName, false, out var baseline) == true);
        Assert.IsNull(baseline);
        Assert.IsTrue(ScenarioExternalTrigger.IsProcessRunning(current.ProcessName, true, out var inputs) == true);
        Assert.IsNotNull(inputs);
        Assert.IsTrue(inputs.Pid > 0);
        var context = new ScenarioMethod(ScenarioMethodType.TriggerContext).GenerateNode();
        Scenario.PublishTriggerContext(context, inputs);
        Assert.AreEqual("process", context.Output[1].RuntimeValue);
        Assert.AreEqual(current.ProcessName, context.Output[6].RuntimeValue);
        Assert.AreEqual(inputs.Pid, context.Output[7].RuntimeValue);
        Assert.AreEqual(inputs.Executable ?? "", context.Output[8].RuntimeValue);
    }

    [TestMethod]
    public void FromHotKey_UsesVirtualDesktopCoordinates_AndFallsBackWithoutService()
    {
        var context = new ScenarioMethod(ScenarioMethodType.TriggerContext).GenerateNode();
        var desktop = DispatchProxy.Create<IDesktopControl, TriggerServices>();
        Scenario.PublishTriggerContext(context, ScenarioRunInputs.FromHotKey(desktop));
        Assert.AreEqual("hotkey", context.Output[1].RuntimeValue);
        Assert.AreEqual((nint)42, context.Output[10].RuntimeValue);
        Assert.AreEqual(-200, context.Output[11].RuntimeValue);
        Assert.AreEqual(123, context.Output[12].RuntimeValue);
        Scenario.PublishTriggerContext(context, ScenarioRunInputs.FromHotKey(null));
        Assert.AreEqual((nint)0, context.Output[10].RuntimeValue);
        Assert.AreEqual(0, context.Output[11].RuntimeValue);
        Assert.AreEqual(0, context.Output[12].RuntimeValue);
    }

    private class TriggerServices : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(PluginCore.Notifications.INotificationService.NotifyAsync) => Task.CompletedTask,
            nameof(IDesktopControl.GetForegroundWindow) => (nint)42,
            nameof(IDesktopControl.GetMousePosition) => new System.Drawing.Point(-200, 123),
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }
}
