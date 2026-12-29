using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class CronTriggerTests
{
    [TestMethod]
    public void TryParse_StandardFiveFieldCron_ReturnsLocalFutureOccurrences()
    {
        Assert.IsTrue(ScenarioSchedule.TryParse("cron:*/15 * * * *", out var schedule));

        var after = new DateTimeOffset(2025, 1, 1, 12, 1, 0, TimeSpan.Zero);
        var occurrences = schedule!.Next(after, 3).ToArray();

        Assert.HasCount(3, occurrences);
        Assert.IsTrue(occurrences[0] > after);
        Assert.IsTrue(occurrences.All(value => value.Minute % 15 == 0 &&
            value.Offset == TimeZoneInfo.Local.GetUtcOffset(value)));
        Assert.AreEqual(occurrences[1], schedule.Next(occurrences[0], 1).Single());
        Assert.IsTrue(occurrences.Zip(occurrences.Skip(1)).All(pair => pair.Second > pair.First));
    }

    [TestMethod]
    [DataRow("cron:*/15 * * *")]
    [DataRow("cron:0 0 9 * * *")]
    [DataRow("cron:60 0 * * *")]
    [DataRow("cron:@daily")]
    [DataRow("cron:0 0 * * *\n")]
    [DataRow("once:2035-02-29T12:00")]
    [DataRow("once:2035-02-28T12:00Z")]
    [DataRow("interval:0:1")]
    [DataRow("interval:1.5:1")]
    [DataRow("interval:1:9223372036854775807")]
    [DataRow("interval:5:")]
    [DataRow("Kitopia_SoftwareStarted")]
    public void TryParse_InvalidOrLegacyTrigger_ReturnsFalse(string trigger)
    {
        Assert.IsFalse(ScenarioSchedule.TryParse(trigger, out var schedule));
        Assert.IsNull(schedule);
    }

    [TestMethod]
    public void TryParse_Once_IsStrictlyAfterAndUsesLocalOffset()
    {
        Assert.IsTrue(ScenarioSchedule.TryParse("once:2035-06-07T08:09", out var schedule));
        var first = schedule!.Next(DateTimeOffset.UnixEpoch, 5).Single();
        Assert.AreEqual(new DateTime(2035, 6, 7, 8, 9, 0), first.DateTime);
        Assert.AreEqual(TimeZoneInfo.Local.GetUtcOffset(first), first.Offset);
        Assert.IsEmpty(schedule.Next(first, 1));
    }

    [TestMethod]
    public void TryParse_Interval_UsesUnixMinuteStartAndSkipsMissedOccurrences()
    {
        Assert.IsTrue(ScenarioSchedule.TryParse("interval:5:100", out var schedule));
        var after = DateTimeOffset.FromUnixTimeSeconds(100 * 60 + 1);
        var occurrences = schedule!.Next(after, 3).ToArray();

        Assert.AreEqual(6000L, schedule.Next(DateTimeOffset.UnixEpoch, 1).Single().ToUnixTimeSeconds());
        Assert.IsEmpty(schedule.Next(after, 0));
        CollectionAssert.AreEqual(new[] { 105L, 110L, 115L },
            occurrences.Select(value => value.ToUnixTimeSeconds() / 60).ToArray());
    }

    [TestMethod]
    public void Validate_ScheduleTrigger_UsesScheduleParserAndKeepsLegacyTriggers()
    {
        using var graph = ScenarioGraphEditing.Create();
        graph.AutoTriggers.Add("cron:0 9 * * 1-5");
        graph.AutoTriggers.Add("Kitopia_SoftwareStarted");

        Assert.IsEmpty(ScenarioGraphEditing.Validate(graph));
        Assert.IsTrue(graph.VerifyGraph());

        graph.IsHaveInputValue = true;
        graph.InputValue.Add("path", new PluginCore.CustomScenario.CustomScenarioValue(typeof(string), ""));
        graph.ActionSurfaces &= graph.CompatibleActionSurfaces;
        var conflict = JsonSerializer.SerializeToElement(ScenarioGraphEditing.Validate(graph).Single());
        Assert.AreEqual("schedule_requires_no_inputs", conflict.GetProperty("code").GetString());
        graph.SchedulesEnabled = false;
        Assert.IsEmpty(ScenarioGraphEditing.Validate(graph));
        graph.AutoTriggers.Add("interval:0:0");
        Assert.IsFalse(graph.VerifyGraph());
        var error = JsonSerializer.SerializeToElement(ScenarioGraphEditing.Validate(graph).Single());
        Assert.AreEqual("invalid_schedule", error.GetProperty("code").GetString());
        Assert.AreEqual("interval:0:0", error.GetProperty("trigger").GetString());
    }

    [TestMethod]
    public void RunScheduled_DisabledOrInvalidGraphNeverStarts()
    {
        using var graph = ScenarioGraphEditing.Create();
        var now = DateTimeOffset.UnixEpoch;
        graph.AutoTriggers.Add("interval:1:0");
        graph.SchedulesEnabled = false;
        graph.CommitTriggers(now.AddMinutes(-1));

        Assert.IsNull(graph.RunScheduled(now));

        graph.SchedulesEnabled = true;
        graph.HasInit = false;
        graph.CommitTriggers(now);
        Assert.IsNull(graph.RunScheduled(now.AddMinutes(1)));
        graph.HasInit = true;
        graph.IsRunning = true;
        Assert.IsNull(graph.RunScheduled(now.AddMinutes(2)));
        graph.IsRunning = false;
        Assert.IsNull(graph.RunScheduled(now.AddMinutes(2)));
        graph.Nodes.RemoveAt(1);
        Assert.IsNull(graph.RunScheduled(now.AddMinutes(3)));
        Assert.AreEqual(default, graph.LastRun);
    }

    [TestMethod]
    [DataRow("modify")]
    [DataRow("replace")]
    [DataRow("nested")]
    [DataRow("recreate")]
    public async Task ExternalTrigger_FileEvents_StartSavedScenario(string operation)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var root = Directory.CreateTempSubdirectory();
            var file = Path.Combine(root.CreateSubdirectory("nested").FullName, "document.txt");
            var previous = ServiceManager.Services;
            using var services = new ServiceCollection().AddSingleton<IPluginManger, PluginMangerService>()
                .AddSingleton<IActionRegistry, ActionRegistry>()
                .AddSingleton(DispatchProxy.Create<PluginCore.Notifications.INotificationService, ScenarioServices>())
                .AddSingleton(DispatchProxy.Create<IHotKetImpl, ScenarioServices>()).BuildServiceProvider();
            ServiceManager.Services = services;
            using var graph = ScenarioGraphEditing.Create();
            try
            {
                var singleFile = operation is "modify" or "replace";
                if (singleFile) File.WriteAllText(file, "initial");
                graph.AutoTriggers.Add(singleFile ? "file:" + file : "directory:" + root.FullName);
                Assert.IsTrue(CustomScenarioManger.Save(graph));
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                graph.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(graph.LastRun)) started.TrySetResult();
                };
                if (operation == "replace")
                {
                    File.WriteAllText(file + ".tmp", "replacement");
                    File.Move(file + ".tmp", file, true);
                }
                else if (operation == "recreate")
                {
                    root.Delete(true);
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    while (!started.Task.IsCompleted)
                    {
                        await Task.Delay(150, timeout.Token);
                        File.AppendAllText(file, "modified");
                    }
                }
                else File.AppendAllText(file, "modified");
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (operation == "nested")
                {
                    await ((Task)typeof(Kitopia.Desktop.Features.CustomScenario.CustomScenario)
                        .GetField("_runTask", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(graph)!)
                        .WaitAsync(TimeSpan.FromSeconds(5));
                    started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    File.WriteAllText(file + ".other", "new file");
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            finally
            {
                try { await CustomScenarioManger.RemoveAsync(graph); }
                finally
                {
                    ServiceManager.Services = previous;
                    root.Delete(true);
                }
            }
            return true;
        });
    }

    [TestMethod]
    public async Task ExternalTrigger_SaveAndRemove_OnlyRunsCommittedRules()
    {
        using var graph = ScenarioGraphEditing.Create();
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IPluginManger, PluginMangerService>()
            .AddSingleton<IActionRegistry, ActionRegistry>()
            .AddSingleton(DispatchProxy.Create<PluginCore.Notifications.INotificationService, ScenarioServices>())
            .AddSingleton(DispatchProxy.Create<IHotKetImpl, ScenarioServices>()).BuildServiceProvider();
        ServiceManager.Services = services;
        try
        {
            graph.AutoTriggers.Add("process:KitopiaTest.exe");
            Assert.IsNull(graph.RunExternal("process:KitopiaTest"));
            Assert.IsTrue(CustomScenarioManger.Save(graph));
            Assert.AreEqual("process:KitopiaTest", graph.AutoTriggers.Single());
            graph.AutoTriggers.Clear();
            Assert.IsNull(graph.RunExternal("process:Other"));
            var run = graph.RunExternal("process:KitopiaTest");
            Assert.IsNotNull(run);
            await run;
            Assert.IsTrue(CustomScenarioManger.Save(graph));
            Assert.IsNull(graph.RunExternal("process:KitopiaTest"));
        }
        finally
        {
            try { await CustomScenarioManger.RemoveAsync(graph); }
            finally { ServiceManager.Services = previous; }
        }
    }

    [TestMethod]
    public void ExternalRule_ChangingKind_ClearsPathAndUsesDistinctPickerIcons()
    {
        var rule = new ExternalTriggerRuleViewModel("directory:" + Path.GetTempPath());
        Assert.IsFalse(rule.HasError);
        Assert.AreEqual("\uf42e", rule.PickerGlyph);
        rule.Value = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Assert.IsTrue(rule.PathUnavailable);
        Assert.IsFalse(rule.HasError);
        rule.Kind = ExternalTriggerRuleViewModel.TriggerKind.File;
        Assert.IsFalse(rule.PathUnavailable);
        Assert.IsTrue(rule.HasError);
        Assert.AreEqual("\uf378", rule.PickerGlyph);
        rule.Value = Environment.ProcessPath!;
        Assert.IsFalse(rule.HasError);
        rule.Kind = ExternalTriggerRuleViewModel.TriggerKind.Process;
        Assert.AreEqual(string.Empty, rule.Value);
        Assert.AreEqual("\uf133", rule.PickerGlyph);
        rule.Value = "Editor.exe";
        Assert.AreEqual("process:Editor", rule.Trigger);
        Assert.IsFalse(ScenarioExternalTrigger.TryParse("process:Editor.exe.exe", out _));
    }

    [TestMethod]
    public void MissingHotKeyService_PreservesLocalBindings()
    {
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().BuildServiceProvider();
        using var graph = ScenarioGraphEditing.Create();
        var run = graph.RunHotKey = new HotKeyModel { IsEnabled = true, IsSelectCtrl = true };
        var stop = graph.StopHotKey = new HotKeyModel { IsEnabled = true, IsSelectAlt = true };
        ServiceManager.Services = services;
        try
        {
            graph.InitHotKey();
            graph.UnRegisterHotKey();
            Assert.AreSame(run, graph.RunHotKey);
            Assert.AreSame(stop, graph.StopHotKey);
            Assert.IsTrue(run.IsEnabled && stop.IsEnabled);
        }
        finally { ServiceManager.Services = previous; }
    }

    [TestMethod]
    public async Task Run_LegacyGraph_PersistsOnlyLocalStateAndNeverCommitsEdits()
    {
        var previous = ServiceManager.Services;
        var configs = ConfigManger.Configs;
        using var services = new ServiceCollection().AddSingleton<IPluginManger, PluginMangerService>()
            .AddSingleton<IActionRegistry, ActionRegistry>()
            .AddSingleton(DispatchProxy.Create<IHotKetImpl, ScenarioServices>()).BuildServiceProvider();
        using var graph = ScenarioGraphEditing.Create();
        var path = KitopiaPaths.GetCustomScenarioFilePath(graph.Uuid);
        var state = Path.Combine(KitopiaPaths.GetScenarioDataDirectory(Guid.Parse(graph.Uuid)), "local.json");
        ServiceManager.Services = services;
        ConfigManger.Configs = new();
        try
        {
            var key = new HotKeyModel { IsEnabled = true, IsSelectCtrl = true };
            var root = JsonSerializer.SerializeToNode(graph, ConfigManger.DefaultOptions)!.AsObject();
            root["RunHotKey"] = JsonSerializer.SerializeToNode(key);
            root["LastRun"] = DateTime.UnixEpoch;
            var original = JsonSerializer.SerializeToUtf8Bytes(root);
            File.WriteAllBytes(path, original);
            CustomScenarioManger.Load(new FileInfo(path));
            var local = CustomScenarioManger.CustomScenarios.Single(item => item.Uuid == graph.Uuid);
            Assert.AreEqual(DateTime.UnixEpoch, local.LastRun);
            Assert.AreEqual(key.UUID, local.RunHotKey!.UUID);
            local.Description = "uncommitted";
            var saved = 0;
            local.Saved += (_, _) => saved++;
            var version = ScenarioDraft.Version(local);
            await local.RunAsync();
            Assert.AreEqual(version, ScenarioDraft.Version(local));
            Assert.AreEqual(0, saved);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
            Assert.IsTrue(File.Exists(state));
            var last = local.LastRun;
            Assert.IsGreaterThan(DateTime.UnixEpoch, last);
            CustomScenarioManger.Reload(local);
            local = CustomScenarioManger.CustomScenarios.Single(item => item.Uuid == graph.Uuid);
            Assert.AreEqual(last, local.LastRun);
            Assert.AreEqual(graph.Description, local.Description);
            Assert.AreEqual(key.UUID, local.RunHotKey!.UUID);
            Assert.IsTrue(local.RunHotKey.IsSelectCtrl);
            File.AppendAllText(path, " ");
            var external = File.ReadAllBytes(path);
            Assert.IsFalse(CustomScenarioManger.Save(local));
            CollectionAssert.AreEqual(external, File.ReadAllBytes(path));
            File.Delete(path);
            Assert.IsFalse(CustomScenarioManger.Save(local));
            Assert.IsFalse(File.Exists(path));
            File.WriteAllBytes(path, original);
            Assert.IsTrue(CustomScenarioManger.Save(local));
            Assert.IsTrue(CustomScenarioManger.HasCurrentDefinition(local));
            using var savedFile = JsonDocument.Parse(File.ReadAllBytes(path));
            Assert.AreEqual(3, savedFile.RootElement.GetProperty("FormatVersion").GetInt32());
            foreach (var name in new[] { "LastRun", "RunHotKey", "StopHotKey", "IsRunning", "InitError", "HasInit" })
                Assert.IsFalse(savedFile.RootElement.TryGetProperty(name, out _), name);
            await CustomScenarioManger.RemoveAsync(local);
            Assert.IsFalse(File.Exists(state));
        }
        finally
        {
            try
            {
                var local = CustomScenarioManger.CustomScenarios.SingleOrDefault(item => item.Uuid == graph.Uuid);
                if (local is not null) await CustomScenarioManger.RemoveAsync(local);
                File.Delete(path);
                if (File.Exists(state)) File.Delete(state);
            }
            finally { ConfigManger.Configs = configs; ServiceManager.Services = previous; }
        }
    }

    [TestMethod]
    public async Task SaveAndReload_UsesCommittedSchedulesOnly_ConsumesEachMinuteOnce()
    {
        using var graph = ScenarioGraphEditing.Create();
        var path = KitopiaPaths.GetCustomScenarioFilePath(graph.Uuid);
        var previous = ServiceManager.Services;
        var configs = ConfigManger.Configs;
        using var services = new ServiceCollection().AddSingleton<IPluginManger, PluginMangerService>()
            .AddSingleton<IActionRegistry, ActionRegistry>()
            .AddSingleton(DispatchProxy.Create<PluginCore.Notifications.INotificationService, ScenarioServices>())
            .AddSingleton(DispatchProxy.Create<IHotKetImpl, ScenarioServices>()).BuildServiceProvider();
        ServiceManager.Services = services;
        ConfigManger.Configs = new();
        try
        {
            var due = DateTimeOffset.FromUnixTimeSeconds((DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 + 10) * 60);
            var rule = FormattableString.Invariant($"interval:5:{due.ToUnixTimeSeconds() / 60}");
            graph.AutoTriggers.Add(rule);
            graph.AutoTriggers.Add(FormattableString.Invariant($"interval:10:{due.ToUnixTimeSeconds() / 60}"));
            Assert.IsNull(graph.RunScheduled(due));
            Assert.IsTrue(CustomScenarioManger.Save(graph));
            graph.AutoTriggers.Clear();
            graph.AutoTriggers.Add("cron:* * * * *");
            Assert.IsNull(graph.RunScheduled(due.AddMinutes(-1)));
            graph.AutoTriggers.Add("interval:0:1");
            Assert.IsFalse(CustomScenarioManger.Save(graph));
            var run = graph.RunScheduled(due);
            Assert.IsNotNull(run);
            await run;
            Assert.AreNotEqual(default, graph.LastRun);
            Assert.IsNull(graph.RunScheduled(due.AddSeconds(59)));
            Assert.IsNull(graph.RunScheduled(due.AddMinutes(6)));
            Assert.IsNull(graph.RunScheduled(due.AddMinutes(5)));

            CustomScenarioManger.Reload(graph);
            var loaded = CustomScenarioManger.CustomScenarios.Single(item => item.Uuid == graph.Uuid);
            Assert.IsTrue(loaded.SchedulesEnabled);
            Assert.AreEqual(rule, loaded.AutoTriggers[0]);
            Assert.IsNull(graph.RunScheduled(due.AddMinutes(10)));
            var next = loaded.RunScheduled(due.AddMinutes(10));
            Assert.IsNotNull(next);
            await next;
            Assert.IsNull(loaded.RunScheduled(due.AddMinutes(10)));
            loaded.SchedulesEnabled = false;
            Assert.IsTrue(CustomScenarioManger.Save(loaded));
            CustomScenarioManger.Reload(loaded);
            loaded = CustomScenarioManger.CustomScenarios.Single(item => item.Uuid == graph.Uuid);
            Assert.IsFalse(loaded.SchedulesEnabled);
            Assert.IsNull(loaded.RunScheduled(due.AddMinutes(15)));
            loaded.SchedulesEnabled = true;
            Assert.IsTrue(CustomScenarioManger.Save(loaded));
            var resumed = loaded.RunScheduled(due.AddMinutes(20));
            Assert.IsNotNull(resumed);
            await resumed;
            loaded.AutoTriggers.Clear();
            Assert.IsTrue(CustomScenarioManger.Save(loaded));
            Assert.IsNull(loaded.RunScheduled(due.AddMinutes(25)));
        }
        finally
        {
            try
            {
                var current = CustomScenarioManger.CustomScenarios.SingleOrDefault(item => item.Uuid == graph.Uuid);
                if (current != null) await CustomScenarioManger.RemoveAsync(current);
                File.Delete(path);
            }
            finally
            {
                ConfigManger.Configs = configs;
                ServiceManager.Services = previous;
            }
        }
    }

    [TestMethod]
    public async Task OpenEditor_ConnectedValuesAllowTwoRuns_ButEditingSkipsAndNeverAutosavesFromWorker()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var previous = ServiceManager.Services;
            var configs = ConfigManger.Configs;
            var editorService = DispatchProxy.Create<ITaskEditorOpenService, ScenarioServices>();
            using var services = new ServiceCollection().AddSingleton<TextNodes>().AddSingleton<ListNodes>()
                .AddSingleton(editorService).AddSingleton(DispatchProxy.Create<PluginCore.Notifications.INotificationService, ScenarioServices>())
                .AddSingleton<IPluginManger, PluginMangerService>().AddSingleton<IActionRegistry, ActionRegistry>()
                .AddSingleton(DispatchProxy.Create<IHotKetImpl, ScenarioServices>()).BuildServiceProvider();
            ServiceManager.Services = services;
            ConfigManger.Configs = new();
            var editor = new TaskEditorViewModel();
            ((ScenarioServices)editorService).Editor = editor;
            using var graph = editor.Scenario;
            var path = KitopiaPaths.GetCustomScenarioFilePath(graph.Uuid);
            try
            {
                var split = PluginNode(typeof(TextNodes).GetMethod(nameof(TextNodes.Split))!, services);
                var count = PluginNode(typeof(ListNodes).GetMethod(nameof(ListNodes.Count))!, services);
                split.Input[1].InputObject.Value = "one\ntwo";
                graph.Nodes.Add(split);
                graph.Nodes.Add(count);
                editor.Connect(((ScenarioMethodNode)graph.Nodes[0]).Output[0], split.Input[0], false);
                editor.Connect(split.Output[0], count.Input[0], false);
                editor.Connect(split.Output[1], count.Input[1], false);
                graph.AutoTriggers.Add("cron:* * * * *");
                Dispatcher.UIThread.RunJobs();
                editor.Load(graph);
                const string started = "Kitopia_SoftwareStarted";
                editor.SetTrigger(started, true);
                Assert.IsTrue(editor.IsModified);
                Assert.IsFalse(graph.AutoTriggers.Contains(started));
                Assert.IsNull(graph.RunTrigger(started));
                editor.SaveCustomScenarioCommand.Execute(null);
                var saved = File.ReadAllText(path);
                count = (ScenarioMethodNode)graph.Nodes[3];
                var draftSplit = (ScenarioMethodNode)editor.Graph.Nodes[2];
                Assert.AreNotSame(graph.Nodes[2], draftSplit);
                var due = DateTimeOffset.UtcNow.AddMinutes(1);
                for (var minute = 0; minute < 2; minute++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsFalse(editor.IsModified);
                    var run = graph.RunScheduled(due.AddMinutes(minute));
                    Assert.IsNotNull(run);
                    await run;
                    Assert.AreEqual(2, count.Output[1].RuntimeValue);
                }
                var triggered = graph.RunTrigger(started);
                Assert.IsNotNull(triggered);
                await triggered;
                draftSplit.Input[1].InputObject.Value = "draft";
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(editor.IsModified);
                Assert.IsNull(graph.RunScheduled(due.AddMinutes(2)));
                Assert.IsNull(graph.RunTrigger(started));
                editor.SetTrigger(started, false);
                Assert.IsTrue(graph.AutoTriggers.Contains(started));
                await Task.Run(async () => await graph.ExecuteAsync(new ActionContext(ActionOrigin.Scenario)));
                Assert.AreEqual(2, count.Output[1].RuntimeValue);
                Assert.AreEqual("one\ntwo", ((ScenarioMethodNode)graph.Nodes[2]).Input[1].InputObject.Value);
                await editor.VerifyNodeCommand.ExecuteAsync(null);
                Assert.AreEqual(1, ((ScenarioMethodNode)editor.Graph.Nodes[3]).Output[1].RuntimeValue);
                Assert.AreEqual(2, count.Output[1].RuntimeValue);
                Assert.AreEqual(saved, File.ReadAllText(path));
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                try { await CustomScenarioManger.RemoveAsync(graph); }
                finally
                {
                    ConfigManger.Configs = configs;
                    ServiceManager.Services = previous;
                }
            }
            return true;
        });
    }

    [TestMethod]
    public async Task RemoveAsync_WaitingDialog_OnlyUnregistersAfterDeleteSucceedsAndClosesWindow()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var previous = ServiceManager.Services;
            var configs = ConfigManger.Configs;
            using var services = new ServiceCollection().AddSingleton<DialogNodes>()
                .AddSingleton(DispatchProxy.Create<PluginCore.Notifications.INotificationService, ScenarioServices>())
                .AddSingleton<IPluginManger, PluginMangerService>().AddSingleton<IActionRegistry, ActionRegistry>()
                .AddSingleton(DispatchProxy.Create<IHotKetImpl, ScenarioServices>()).BuildServiceProvider();
            var registry = services.GetRequiredService<IActionRegistry>();
            var hotKeys = (ScenarioServices)services.GetRequiredService<IHotKetImpl>();
            await using var graph = ScenarioGraphEditing.Create();
            var path = KitopiaPaths.GetCustomScenarioFilePath(graph.Uuid);
            var opened = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => opened.TrySetResult(window));
            ServiceManager.Services = services;
            ConfigManger.Configs = new();
            try
            {
                var message = PluginNode(typeof(DialogNodes).GetMethod(nameof(DialogNodes.Message))!, services);
                graph.Nodes.Add(message);
                graph.RunHotKey = new HotKeyModel { IsEnabled = true };
                graph.StopHotKey = new HotKeyModel { IsEnabled = true };
                Assert.IsTrue(TaskEditorViewModel.TryConnect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], message.Input[0], null));
                graph.AutoTriggers.Add("cron:* * * * *");
                Assert.IsTrue(CustomScenarioManger.Save(graph));
                if (OperatingSystem.IsWindows())
                {
                    using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    await Assert.ThrowsAsync<IOException>(() => CustomScenarioManger.RemoveAsync(graph));
                    Assert.IsEmpty(hotKeys.RemovedHotKeys);
                    Assert.AreSame(graph, registry.Find(graph.Definition.Id));
                    Assert.IsTrue(CustomScenarioManger.CustomScenarios.Contains(graph));
                }
                var run = graph.RunScheduled(DateTimeOffset.UtcNow.AddMinutes(1));
                Assert.IsNotNull(run);
                var window = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsTrue(window.IsVisible);
                var deletion = CustomScenarioManger.RemoveAsync(graph);
                Assert.IsFalse(File.Exists(path));
                CustomScenarioManger.Reload(graph);
                CollectionAssert.AreEquivalent(new[] { graph.RunHotKey.UUID, graph.StopHotKey.UUID }, hotKeys.RemovedHotKeys);
                Assert.IsNull(registry.Find(graph.Definition.Id));
                Assert.IsFalse(CustomScenarioManger.CustomScenarios.Any(item => item.Uuid == graph.Uuid));
                await deletion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsTrue(run.IsCompletedSuccessfully);
                Assert.IsFalse(window.IsVisible);
                Assert.IsFalse(File.Exists(path));
            }
            finally
            {
                try { await CustomScenarioManger.RemoveAsync(graph); }
                finally
                {
                    ConfigManger.Configs = configs;
                    ServiceManager.Services = previous;
                }
            }
            return true;
        });
    }

    private static ScenarioMethodNode PluginNode(MethodInfo method, IServiceProvider services) =>
        new ScenarioMethod(method, new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } },
            method.GetCustomAttribute<ScenarioMethodAttribute>()!, ScenarioMethodType.PluginMethod, services).GenerateNode();

    private class ScenarioServices : DispatchProxy
    {
        public TaskEditorViewModel? Editor { get; set; }
        public List<string> RemovedHotKeys { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IHotKetImpl.Remove)) RemovedHotKeys.Add((string)args![0]!);
            return targetMethod?.Name switch
            {
                nameof(ITaskEditorOpenService.IsEditing) when Dispatcher.UIThread.CheckAccess() =>
                    Editor?.Scenario == args![0] && (!(bool)args[1]! || Editor!.IsModified),
                nameof(PluginCore.Notifications.INotificationService.NotifyAsync) => Task.CompletedTask,
                nameof(IHotKetImpl.Remove) or nameof(IHotKetImpl.Register) => true,
                _ => throw new NotSupportedException(targetMethod?.Name)
            };
        }
    }

    [TestMethod]
    public void McpDraft_AcceptsScheduleSyntaxAndRejectsInvalidRules()
    {
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IPluginManger, PluginMangerService>()
            .BuildServiceProvider();
        ServiceManager.Services = services;
        var draft = new ScenarioDraft(null);
        try
        {
            using var operations = JsonDocument.Parse("[]");
            draft.Apply(operations.RootElement, null, ["cron:0 9 * * 1-5", "once:2035-06-07T08:09",
                "interval:15:100"], default);
            Assert.AreEqual(1, draft.Revision);
            Assert.HasCount(3, draft.Graph.AutoTriggers);
            Assert.IsFalse(CustomScenarioManger.CustomScenarios.Contains(draft.Graph));
            Assert.IsTrue(draft.Graph.SchedulesEnabled);
            draft.Graph.SchedulesEnabled = false;
            using var preview = ScenarioDraft.Copy(draft.Graph);
            Assert.IsFalse(preview.SchedulesEnabled);
            Assert.IsNull(preview.RunScheduled(DateTimeOffset.Now.AddMinutes(1)));
            Assert.ThrowsExactly<McpException>(() => draft.Apply(operations.RootElement, null,
                ["cron:* * * * *", "cron:invalid"], default));
            Assert.AreEqual(1, draft.Revision);
            Assert.HasCount(3, draft.Graph.AutoTriggers);
        }
        finally
        {
            draft.Graph.Dispose();
            ServiceManager.Services = previous;
        }
    }
}
