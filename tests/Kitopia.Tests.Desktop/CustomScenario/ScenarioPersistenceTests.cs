using System.Text.Json;
using System.Reflection;
using KitopiaEx.CustomScenarioMethods;
using PluginCore.CustomScenario.Attribute.Scenario;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using Mat = OpenCvSharp.Mat;
using MatType = OpenCvSharp.MatType;
using Scalar = OpenCvSharp.Scalar;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioPersistenceTests
{
    [TestMethod]
    public async Task FixedPaths_RoundTrip_KeepPickerKindsAndOrderedValuesButDiscardRuntimeOutput()
    {
        var previous = ServiceManager.Services;
        using var services = CreateServices();
        ServiceManager.Services = services;
        using var scenario = NewScenario();
        try
        {
            var constants = ScenarioMethodCategoryGroup.ForEditor(null, scenario).Childrens["lang.kitopia.scenarios.base_types"];
            string[] files = ["z 1.txt", "资料/a,b.txt"];
            Dictionary<string, object> paths = new()
            {
                ["filePath"] = files[0], ["directory"] = "资料", ["outputPath"] = "new.png", ["files"] = files
            };
            foreach (var (binding, value) in paths)
            {
                var template = constants.Methods.Values.Single(node => node.Input.Single().BindingName == binding);
                var node = (ScenarioMethodNode)template.Copy();
                node.Input.Single().InputObject.Value = value;
                node.Output.Single().InputObject.Value = binding == "files" ? new[] { "transient" } : "transient";
                scenario.Nodes.Add(node);
            }
            var json = JsonSerializer.Serialize(scenario, ConfigManger.DefaultOptions);
            Assert.DoesNotContain("transient", json);
            using var loaded = JsonSerializer.Deserialize<Kitopia.Desktop.Features.CustomScenario.CustomScenario>(json, ConfigManger.DefaultOptions)!;
            Assert.HasCount(paths.Count, loaded.Nodes);
            foreach (var node in loaded.Nodes.Cast<ScenarioMethodNode>())
            {
                var input = node.Input.Single();
                Assert.IsTrue(input.OnlySelfInput);
                Assert.IsTrue(input.InputObject.IsSelf);
                Assert.IsTrue(await node.InvokeAsync(CancellationToken.None, [], loaded.Values, loaded.TempValue, loaded.InputValue));
                var result = node.Output.Single().RuntimeValue;
                if (input.BindingName == "files")
                    CollectionAssert.AreEqual(files, ((IReadOnlyList<string>)result!).ToArray());
                else
                    Assert.AreEqual(paths[input.BindingName!], result);
            }
        }
        finally
        {
            ServiceManager.Services = previous;
        }
    }

    [TestMethod]
    public void Save_SerializationFailure_PreservesFileAndUnsavedState()
    {
        var scenario = NewScenario();
        var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
        var previousServices = ServiceManager.Services;
        using var provider = CreateServices();
        ServiceManager.Services = provider;
        File.WriteAllText(path, "previous");
        scenario.Values.Add("unsupported", new CustomScenarioValue(typeof(Guid), Guid.NewGuid())
        {
            IsSelf = true
        });
        try
        {
            Assert.IsFalse(CustomScenarioManger.Save(scenario));
            Assert.AreEqual("previous", File.ReadAllText(path));
            Assert.IsFalse(CustomScenarioManger.CustomScenarios.Contains(scenario));
        }
        finally
        {
            ServiceManager.Services = previousServices;
            File.Delete(path);
            CustomScenarioManger.CustomScenarios.Remove(scenario);
            scenario.Dispose();
        }
    }

    [TestMethod]
    public void SaveEditedEntries_WriteThrows_RestoresSavedGraphAndRetryableDraft()
    {
        var previous = ServiceManager.Services;
        using var provider = CreateServices();
        ServiceManager.Services = provider;
        using var original = new Kitopia.Desktop.Features.CustomScenario.CustomScenario { Uuid = "invalid\0path" };
        using var draft = ScenarioGraphEditing.Create();
        var nodes = original.Nodes;
        var connections = original.Connections;
        var inputs = original.InputValue;
        var editedNodes = draft.Nodes;
        var dependencies = original.Dependencies;
        var automatic = original.AutoDependencyNames;
        dependencies["Kitopia"] = "[0.0.0-0,)";
        try
        {
            Assert.ThrowsExactly<ArgumentException>(() => original.SaveEditedEntries(ActionSurface.Home,
                new(), new(), draft));
            Assert.AreSame(dependencies, original.Dependencies);
            Assert.AreSame(automatic, original.AutoDependencyNames);
            Assert.AreSame(nodes, original.Nodes);
            Assert.AreSame(connections, original.Connections);
            Assert.AreSame(inputs, original.InputValue);
            Assert.IsNull(original.ActionSurfaces);
            Assert.AreSame(editedNodes, draft.Nodes);
            Assert.HasCount(2, draft.Nodes);
        }
        finally
        {
            ServiceManager.Services = previous;
        }
    }

    [TestMethod]
    public void SaveEditedEntries_BlankName_PreservesFileAndRegisteredAction()
    {
        var previous = ServiceManager.Services;
        using var provider = CreateServices();
        ServiceManager.Services = provider;
        using var original = NewScenario();
        using var draft = ScenarioGraphEditing.Create();
        var path = KitopiaPaths.GetCustomScenarioFilePath(original.Uuid);
        try
        {
            Assert.IsTrue(CustomScenarioManger.Save(original));
            var saved = File.ReadAllBytes(path);
            original.Name = "  ";
            Assert.IsFalse(original.SaveEditedEntries(ActionSurface.Home, new(), new(), draft));
            CollectionAssert.AreEqual(saved, File.ReadAllBytes(path));
            Assert.AreSame(original, provider.GetRequiredService<IActionRegistry>().Find(original.Definition.Id));
            Assert.HasCount(2, draft.Nodes);
        }
        finally
        {
            CustomScenarioManger.CustomScenarios.Remove(original);
            File.Delete(path);
            ServiceManager.Services = previous;
        }
    }

    [TestMethod]
    public void SaveEditedEntries_NotificationThrows_KeepsCommittedGraphAndDependencies()
    {
        var previous = ServiceManager.Services;
        using var provider = CreateServices();
        ServiceManager.Services = provider;
        using var original = NewScenario();
        using var draft = ScenarioGraphEditing.Create();
        var editedNodes = draft.Nodes;
        var path = KitopiaPaths.GetCustomScenarioFilePath(original.Uuid);
        original.Dependencies["unused"] = "[2.0.0,)";
        original.AutoDependencyNames.Add("unused");
        original.Dependencies["Kitopia"] = "[1.0.0,2.0.0)";
        original.Saved += (_, _) => throw new IOException("Test notification failure");
        try
        {
            Assert.IsTrue(original.SaveEditedEntries(ActionSurface.Home, new(), new(), draft));
            Assert.AreSame(editedNodes, original.Nodes);
            Assert.AreEqual(PluginCore.Notifications.NotificationSeverity.Warning, ((SilentNotificationService)provider.GetRequiredService<PluginCore.Notifications.INotificationService>()).LastSeverity);
            Assert.IsEmpty(draft.Nodes);
            Assert.AreEqual("Kitopia", original.Dependencies.Single().Key);
            using var saved = JsonDocument.Parse(File.ReadAllBytes(path));
            Assert.AreEqual(original.Dependencies["Kitopia"], saved.RootElement.GetProperty("LegacyProductVersion").GetString());
            Assert.AreEqual("[0.0.0]", saved.RootElement.GetProperty("Dependencies").GetProperty("Kitopia").GetString());
        }
        finally
        {
            CustomScenarioManger.CustomScenarios.Remove(original);
            File.Delete(path);
            ServiceManager.Services = previous;
        }
    }

    [TestMethod]
    public async Task Save_RepairedRequiredConnection_RestoresAvailabilityWithoutTriggers()
    {
        var previous = ServiceManager.Services;
        using var provider = CreateServices();
        ServiceManager.Services = provider;
        using var scenario = ScenarioGraphEditing.Create();
        scenario.Name = "Repaired branch";
        var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
        try
        {
            var branch = new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode();
            scenario.Nodes.Add(branch);
            scenario.Connections.Add(new ConnectionItem
                { Source = ((ScenarioMethodNode)scenario.Nodes[0]).Output[0], Target = branch.Input[0] });
            Assert.IsFalse(scenario.VerifyGraph());
            Assert.AreEqual(NodeStatus.Error, branch.Status);
            var constants = ScenarioMethodCategoryGroup.ForEditor(null, scenario).Childrens["lang.kitopia.scenarios.base_types"];
            var value = (ScenarioMethodNode)constants.Methods.Values.Single(node =>
                node.Input.Single().InputObject.SerializeType == typeof(bool)).Copy();
            Assert.AreEqual(false, value.Input.Single().InputObject.Value);
            scenario.Nodes.Add(value);
            scenario.Connections.Add(new ConnectionItem { Source = value.Output.Single(), Target = branch.Input[1] });
            Assert.IsTrue(CustomScenarioManger.Save(scenario));
            Assert.IsTrue(scenario.HasInit, scenario.InitError);
            Assert.AreEqual(NodeStatus.PreliminaryVerified, branch.Status);
            Assert.IsNull(branch.RunError);
            var registry = (ActionRegistry)provider.GetRequiredService<IActionRegistry>();
            await registry.RunScenarioManuallyAsync(scenario, CancellationToken.None);
            Assert.AreNotEqual(default, scenario.LastRun);
        }
        finally
        {
            CustomScenarioManger.CustomScenarios.Remove(scenario);
            File.Delete(path);
            ServiceManager.Services = previous;
        }
    }

    [TestMethod]
    public void Save_TemporaryValue_PersistsDefinitionWithoutClearingRuntimeValue()
    {
        var scenario = NewScenario();
        var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
        var previousServices = ServiceManager.Services;
        using var provider = CreateServices();
        ServiceManager.Services = provider;
        CustomScenarioManger.CustomScenarios.Add(scenario);
        scenario.TempValue.Add("counter", new CustomScenarioValue(typeof(int), 23));
        try
        {
            Assert.IsTrue(CustomScenarioManger.Save(scenario));
            Assert.AreEqual(23, scenario.TempValue["counter"].Value);
            var version = ScenarioDraft.Version(scenario);
            scenario.TempValue["counter"].Value = 24;
            Assert.AreEqual(version, ScenarioDraft.Version(scenario));
            using var draft = ScenarioDraft.Copy(scenario);
            Assert.AreEqual(typeof(int), draft.TempValue["counter"].SerializeType);
            Assert.IsNull(draft.TempValue["counter"].Value);
            Assert.IsNull(draft.DefinitionFileVersion);
            Assert.IsFalse(CustomScenarioManger.Save(draft));
            var loaded = JsonSerializer.Deserialize<Kitopia.Desktop.Features.CustomScenario.CustomScenario>(
                File.ReadAllText(path), ConfigManger.DefaultOptions);
            Assert.IsNotNull(loaded);
            Assert.AreEqual(typeof(int), loaded.TempValue["counter"].SerializeType);
            Assert.IsNull(loaded.TempValue["counter"].Value);
            loaded.Dispose();
        }
        finally
        {
            ServiceManager.Services = previousServices;
            File.Delete(path);
            CustomScenarioManger.CustomScenarios.Remove(scenario);
            scenario.Dispose();
        }
    }

    [TestMethod]
    public void Save_HotKeyRegistrationFailure_StillReportsPersistedScenario()
    {
        var scenario = NewScenario();
        var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
        var previousServices = ServiceManager.Services;
        using var provider = CreateServices();
        ServiceManager.Services = provider;
        scenario.RunHotKey = new HotKeyModel { IsEnabled = true };
        try
        {
            Assert.IsTrue(CustomScenarioManger.Save(scenario));
            Assert.IsTrue(File.Exists(path));
            Assert.IsTrue(CustomScenarioManger.CustomScenarios.Contains(scenario));
        }
        finally
        {
            ServiceManager.Services = previousServices;
            File.Delete(path);
            CustomScenarioManger.CustomScenarios.Remove(scenario);
            scenario.Dispose();
        }
    }

    [TestMethod]
    public void Load_MissingPluginType_KeepsManageableFailureEntry()
    {
        var scenario = NewScenario();
        var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
        var previousServices = ServiceManager.Services;
        using var provider = CreateServices();
        ServiceManager.Services = provider;
        scenario.Values.Add("input", new CustomScenarioValue(typeof(int), 1) { IsSelf = true });
        var json = JsonSerializer.Serialize(scenario, ConfigManger.DefaultOptions)
            .Replace("System System.Int32", "AbsentPlugin Missing.Type", StringComparison.Ordinal);
        File.WriteAllText(path, json);
        try
        {
            CustomScenarioManger.Load(new FileInfo(path));

            var failed = CustomScenarioManger.CustomScenarios.Single(item => item.Uuid == scenario.Uuid);
            Assert.IsFalse(failed.HasInit);
            Assert.AreEqual(scenario.Name, failed.Name);
            StringAssert.Contains(failed.InitError!, "AbsentPlugin");
        }
        finally
        {
            ServiceManager.Services = previousServices;
            File.Delete(path);
            foreach (var item in CustomScenarioManger.CustomScenarios.Where(item => item.Uuid == scenario.Uuid).ToArray())
            {
                CustomScenarioManger.CustomScenarios.Remove(item);
                item.Dispose();
            }
            scenario.Dispose();
        }
    }

    [TestMethod]
    public void Load_MissingPluginTrigger_PreservesSelectionAndRecoversWhenRegistered()
    {
        using var scenario = NewScenario();
        scenario.Nodes.Add(new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode());
        scenario.Nodes.Add(new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode());
        var trigger = "fixture_" + Guid.NewGuid().ToString("N");
        scenario.AutoTriggers.Add(trigger);
        var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
        var previousServices = ServiceManager.Services;
        using var provider = CreateServices();
        ServiceManager.Services = provider;
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(scenario, ConfigManger.DefaultOptions));
            CustomScenarioManger.Load(new FileInfo(path));
            var failed = CustomScenarioManger.CustomScenarios.Single(item => item.Uuid == scenario.Uuid);
            Assert.IsFalse(failed.HasInit);
            StringAssert.Contains(failed.InitError!, trigger);
            CollectionAssert.AreEqual(new[] { trigger }, failed.AutoTriggers.ToArray());
            CustomScenarioManger.CustomScenarios.Remove(failed);
            failed.Dispose();

            CustomScenarioGlobe.Triggers.Add(trigger, new CustomScenarioTriggerInfo { PluginInfo = "fixture" });
            CustomScenarioManger.Load(new FileInfo(path));
            var recovered = CustomScenarioManger.CustomScenarios.Single(item => item.Uuid == scenario.Uuid);
            Assert.IsTrue(recovered.HasInit);
            Assert.IsNull(recovered.InitError);
            Assert.IsTrue(recovered.IsUseThePlugin("fixture"));
        }
        finally
        {
            foreach (var item in CustomScenarioManger.CustomScenarios.Where(item => item.Uuid == scenario.Uuid).ToArray())
            {
                CustomScenarioManger.CustomScenarios.Remove(item);
                item.Dispose();
            }
            CustomScenarioGlobe.Triggers.Remove(trigger);
            File.Delete(path);
            ServiceManager.Services = previousServices;
        }
    }

    [TestMethod]
    public async Task SaveAndLoad_SelectedCaptureEntry_ReceivesCaptureAndRejectsExplorer()
    {
        using var original = NewScenario();
        original.Nodes.Add(new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode());
        original.Nodes.Add(new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode());
        original.ActionSurfaces = ActionSurface.ScreenCapture | ActionSurface.Explorer;
        original.IsHaveInputValue = true;
        original.InputValue.Add("selectedRegion", new CustomScenarioValue(typeof(ScreenCaptureResult), null!));
        original.InputValue.Add("pixels", new CustomScenarioValue(typeof(Mat), null!));
        var path = KitopiaPaths.GetCustomScenarioFilePath(original.Uuid);
        var previousServices = ServiceManager.Services;
        using var provider = CreateServices();
        ServiceManager.Services = provider;
        try
        {
            Assert.IsTrue(CustomScenarioManger.Save(original));
            CustomScenarioManger.CustomScenarios.Remove(original);
            CustomScenarioManger.Load(new FileInfo(path));
            var registry = provider.GetRequiredService<IActionRegistry>();
            var loaded = CustomScenarioManger.CustomScenarios.Single(item => item.Uuid == original.Uuid);

            Assert.AreEqual(original.ActionSurfaces, loaded.ActionSurfaces);
            Assert.AreSame(loaded, registry.GetActions(ActionSurface.ScreenCapture).Single());
            Assert.IsEmpty(registry.GetActions(ActionSurface.Explorer));
            Assert.IsEmpty(registry.GetActions(ActionSurface.Home));
            using var image = new Mat(4, 4, MatType.CV_8UC4, Scalar.Black);
            var capture = new ScreenCaptureResult { Source = image };
            await registry.ExecuteAsync(loaded.Definition.Id, new ActionContext(ActionOrigin.ScreenCapture,
                new Dictionary<string, object?> { ["capture"] = capture, ["image"] = image }));
            Assert.IsFalse(image.IsDisposed);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                registry.ExecuteAsync(loaded.Definition.Id, new ActionContext(ActionOrigin.Explorer)).AsTask());
        }
        finally
        {
            foreach (var scenario in CustomScenarioManger.CustomScenarios.Where(item => item.Uuid == original.Uuid).ToArray())
            {
                CustomScenarioManger.CustomScenarios.Remove(scenario);
                scenario.Dispose();
            }
            File.Delete(path);
            ServiceManager.Services = previousServices;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Editor_SaveCaptureEntry_HomeCollectsOneCaptureOrCancels(bool cancel)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var editor = new TaskEditorViewModel();
            var scenario = editor.Scenario;
            var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
            using var image = new Mat(4, 4, MatType.CV_8UC4, Scalar.Black);
            var picker = new CapturePicker(image, cancel);
            var previousServices = ServiceManager.Services;
            using var provider = new ServiceCollection()
                .AddSingleton<IPluginManger, PluginMangerService>()
                .AddSingleton<PluginCore.Notifications.INotificationService, SilentNotificationService>()
                .AddSingleton<IActionRegistry, ActionRegistry>()
                .AddSingleton<IScreenCaptureWindow>(picker)
                .BuildServiceProvider();
            ServiceManager.Services = provider;
            try
            {
                editor.ActionSurfaceOptions.Single(option => option.Surface == ActionSurface.ScreenCapture).IsSelected = true;
                editor.SaveCustomScenarioCommand.Execute(null);
                Assert.IsFalse(editor.IsModified);
                Assert.AreEqual(ActionSurface.Home | ActionSurface.Scenario | ActionSurface.ScreenCapture,
                    scenario.ActionSurfaces);
                CustomScenarioManger.CustomScenarios.Remove(scenario);
                CustomScenarioManger.Load(new FileInfo(path));
                var loaded = CustomScenarioManger.CustomScenarios.Single(item => item.Uuid == scenario.Uuid);
                Assert.IsTrue(loaded.IsHaveInputValue);
                Assert.AreEqual(typeof(ScreenCaptureResult), loaded.InputValue["capture"].SerializeType);
                Assert.AreEqual(1, loaded.InputValue.Count);
                var port = ((ScenarioMethodNode)loaded.Nodes[0]).Output.Single(output => output.BindingName == "capture");
                Assert.AreEqual(typeof(ScreenCaptureResult), port.InputObject.SerializeType);
                Assert.IsTrue(loaded.Definition.Inputs.All(input => input.Required && input.RequestIfMissing));
                var registry = provider.GetRequiredService<IActionRegistry>();
                Assert.AreSame(loaded, registry.GetActions(ActionSurface.Home).Single());
                var execution = registry.ExecuteAsync(loaded.Definition.Id, new ActionContext(ActionOrigin.Home)).AsTask();
                if (cancel)
                {
                    await Assert.ThrowsAsync<OperationCanceledException>(() => execution);
                    Assert.AreEqual(default, loaded.LastRun);
                    Assert.IsFalse(image.IsDisposed);
                }
                else
                {
                    await execution;
                    Assert.AreNotEqual(default, loaded.LastRun);
                    Assert.IsTrue(image.IsDisposed);
                }
                Assert.AreEqual(1, picker.Calls);
            }
            finally
            {
                foreach (var item in CustomScenarioManger.CustomScenarios.Where(item => item.Uuid == scenario.Uuid).ToArray())
                {
                    CustomScenarioManger.CustomScenarios.Remove(item);
                    item.Dispose();
                }
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                scenario.Dispose();
                File.Delete(path);
                ServiceManager.Services = previousServices;
            }
            return true;
        });
    }

    [TestMethod]
    public async Task Editor_DeletingSavedEdgeAndEditingSettings_DoesNotChangeRegisteredExecutionUntilSave()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var previous = ServiceManager.Services;
            using var provider = CreateServices();
            ServiceManager.Services = provider;
            var editor = new TaskEditorViewModel();
            using var saved = editor.Scenario;
            var path = KitopiaPaths.GetCustomScenarioFilePath(saved.Uuid);
            try
            {
                saved.Name = "committed";
                var split = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
                saved.Nodes.Add(split);
                editor.Connect(((ScenarioMethodNode)saved.Nodes[0]).Output[0], split.Input[0]);
                editor.SaveCustomScenarioCommand.Execute(null);
                Assert.IsFalse(editor.IsModified);
                Assert.AreNotSame(saved, editor.Graph);
                var action = provider.GetRequiredService<IActionRegistry>().GetActions(ActionSurface.Home).Single();
                Assert.AreSame(saved, action);
                var edge = saved.Connections.Single();
                editor.DelConnectionCommand.Execute(editor.Graph.Connections.Single());
                editor.Graph.Name = "edited";
                editor.Graph.Keys.Add("key");
                editor.Graph.ExecutionManual = false;
                editor.Graph.TickIntervalSecond = 42;
                editor.Graph.Values.Add("counter", new CustomScenarioValue(typeof(int), 1) { IsSelf = true });
                Assert.IsTrue(editor.IsModified);
                Assert.IsEmpty(editor.Graph.Connections);
                Assert.AreSame(edge, saved.Connections.Single());
                Assert.IsTrue(edge.Target.IsConnected);
                Assert.AreEqual("committed", action.Definition.Name);
                Assert.IsTrue(saved.ExecutionManual);
                Assert.IsEmpty(saved.Keys);
                Assert.IsEmpty(saved.Values);
                await action.ExecuteAsync(new ActionContext(ActionOrigin.Home));
                Assert.AreEqual(NodeStatus.Verified, edge.Target.Source.Status);
                Assert.AreEqual(default, editor.Graph.LastRun);
                editor.SaveCustomScenarioCommand.Execute(null);
                Assert.IsFalse(editor.IsModified);
                Assert.IsEmpty(saved.Connections);
                Assert.AreEqual("edited", action.Definition.Name);
                Assert.AreEqual("key", saved.Keys.Single());
                Assert.AreEqual(42d, saved.TickIntervalSecond);
                Assert.IsFalse(saved.ExecutionManual);
                editor.Graph.Values["counter"].Value = 2;
                Assert.AreEqual(1, saved.Values["counter"].Value);
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                if (editor.Graph != saved) editor.Graph.Dispose();
                CustomScenarioManger.CustomScenarios.Remove(saved);
                ServiceManager.Services = previous;
                File.Delete(path);
                saved.DeleteLocalState();
            }
            return true;
        });
    }

    [TestMethod]
    public async Task Editor_ReopenSavedScenario_DeselectEntryRemovesOnlyItsAutoCreatedInputs()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var editor = new TaskEditorViewModel();
            var reopenedEditor = new TaskEditorViewModel();
            using var original = editor.Scenario;
            using var initial = reopenedEditor.Scenario;
            var path = KitopiaPaths.GetCustomScenarioFilePath(original.Uuid);
            using var image = new Mat(4, 4, MatType.CV_8UC4, Scalar.Black);
            var previousServices = ServiceManager.Services;
            using var provider = CreateServices();
            ServiceManager.Services = provider;
            try
            {
                editor.InputValues.Add("region", new CustomScenarioValue(typeof(Mat), null!));
                editor.ActionSurfaceOptions.Single(option => option.Surface == ActionSurface.ScreenCapture).IsSelected = true;
                var start = (ScenarioMethodNode)original.Nodes[0];
                var knot = new KnotNodeViewModel();
                knot.Connector = new ConnectorItem
                {
                    Source = knot, ConnectorType = ConnectorType.Both,
                    InputObject = new CustomScenarioValue(typeof(ScreenCaptureResult), null!)
                };
                original.Nodes.Add(knot);
                editor.Connect(start.Output.Single(port => port.BindingName == "capture"), knot.Connector);
                editor.SaveCustomScenarioCommand.Execute(null);
                CustomScenarioManger.CustomScenarios.Remove(original);
                CustomScenarioManger.Load(new FileInfo(path));
                var loaded = CustomScenarioManger.CustomScenarios.Single(item => item.Uuid == original.Uuid);
                reopenedEditor.Load(loaded);
                var screenshot = reopenedEditor.ActionSurfaceOptions.Single(option => option.Surface == ActionSurface.ScreenCapture);
                Assert.IsTrue(screenshot.IsSelected);
                Assert.AreEqual(typeof(ScreenCaptureResult), loaded.InputValue["capture"].SerializeType);
                var savedEdge = loaded.Connections.Single();

                screenshot.IsSelected = false;

                CollectionAssert.AreEqual(new[] { "region" }, reopenedEditor.InputValues.Keys.ToArray());
                CollectionAssert.AreEquivalent(new[] { "region", "capture" }, loaded.InputValue.Keys.ToArray());
                CollectionAssert.AreEqual(new[] { "capture" }, loaded.AutoCreatedInputNames.ToArray());
                Assert.IsTrue(reopenedEditor.IsModified);
                Assert.IsEmpty(reopenedEditor.Graph.Connections);
                Assert.AreSame(savedEdge, loaded.Connections.Single());
                await loaded.RunAsync(new Dictionary<string, object?>
                {
                    ["region"] = image,
                    ["capture"] = new ScreenCaptureResult { Source = image }
                });
                using var persisted = JsonSerializer.Deserialize<Kitopia.Desktop.Features.CustomScenario.CustomScenario>(
                    File.ReadAllText(path), ConfigManger.DefaultOptions)!;
                Assert.AreEqual(ActionSurface.Home | ActionSurface.Scenario | ActionSurface.ScreenCapture, persisted.ActionSurfaces);
                CollectionAssert.AreEquivalent(new[] { "region", "capture" }, persisted.InputValue.Keys.ToArray());
                Assert.AreSame(image, ((ScreenCaptureResult)savedEdge.Target.RuntimeValue!).Source);
                Assert.AreSame(((ScenarioMethodNode)persisted.Nodes[0]).Output.Single(port => port.BindingName == "capture"),
                    persisted.Connections.Single().Source);
                Assert.AreNotEqual(default, loaded.LastRun);

                var draft = reopenedEditor.Graph;
                draft.Values.Add("unsupported", new CustomScenarioValue(typeof(Guid), Guid.NewGuid()) { IsSelf = true });
                reopenedEditor.SaveCustomScenarioCommand.Execute(null);
                Assert.IsTrue(reopenedEditor.IsModified);
                Assert.AreSame(draft, reopenedEditor.Graph);
                Assert.AreSame(savedEdge, loaded.Connections.Single());
                Assert.IsTrue(loaded.InputValue.ContainsKey("capture"));
                Assert.IsFalse(loaded.Values.ContainsKey("unsupported"));
                draft.Values.Remove("unsupported");
                reopenedEditor.SaveCustomScenarioCommand.Execute(null);
                Assert.AreSame(draft, reopenedEditor.Graph);
                Assert.AreNotSame(loaded, reopenedEditor.Graph);

                Assert.IsFalse(reopenedEditor.IsModified);
                Assert.AreEqual(ActionSurface.Home | ActionSurface.Scenario, loaded.ActionSurfaces);
                CollectionAssert.AreEqual(new[] { "region" }, loaded.InputValue.Keys.ToArray());
                Assert.IsEmpty(loaded.AutoCreatedInputNames);
                Assert.IsEmpty(loaded.Connections);
                Assert.IsFalse(((ScenarioMethodNode)loaded.Nodes[0]).Output.Any(port => port.BindingName == "capture"));
            }
            finally
            {
                foreach (var item in CustomScenarioManger.CustomScenarios.Where(item => item.Uuid == original.Uuid).ToArray())
                {
                    CustomScenarioManger.CustomScenarios.Remove(item);
                    item.Dispose();
                }
                File.Delete(path);
                ServiceManager.Services = previousServices;
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                WeakReferenceMessenger.Default.UnregisterAll(reopenedEditor);
            }
            return true;
        });
    }

    [TestMethod]
    public void ActionEntries_WithFileAndWindowInputs_UsesOnlyCompatibleSelectedEntries()
    {
        using var scenario = NewScenario();
        scenario.ActionSurfaces = ActionSurface.QuickMenu | ActionSurface.Explorer | ActionSurface.ScreenCapture;
        scenario.IsHaveInputValue = true;
        scenario.InputValue.Add("pathList", new CustomScenarioValue(typeof(IReadOnlyList<string>), null!));
        scenario.InputValue.Add("activeWindow", new CustomScenarioValue(typeof(nint), null!));

        Assert.AreEqual(ActionSurface.QuickMenu, scenario.Definition.Surfaces);
        var context = scenario.BindSurfaceInputs(new ActionContext(ActionOrigin.QuickMenu,
            new Dictionary<string, object?> { ["files"] = new[] { "example.txt" }, ["sourceWindow"] = (nint)42 }));
        CollectionAssert.AreEqual(new[] { "example.txt" }, context.GetValue<IReadOnlyList<string>>("pathList")!.ToArray());
        Assert.AreEqual((nint)42, context.GetValue<nint>("activeWindow"));
    }

    [TestMethod]
    public void ActionEntries_LegacyScenarioWithWindowInput_FiltersIncompatibleDefaults()
    {
        using var scenario = NewScenario();
        scenario.IsHaveInputValue = true;
        scenario.InputValue.Add("activeWindow", new CustomScenarioValue(typeof(nint), null!));

        Assert.AreEqual(ActionSurface.QuickMenu | ActionSurface.Scenario, scenario.Definition.Surfaces);
    }

    [TestMethod]
    public void Deserialize_LegacyScenarioWithoutEntries_KeepsOriginalSurfaces()
    {
        using var scenario = JsonSerializer.Deserialize<Kitopia.Desktop.Features.CustomScenario.CustomScenario>("{}",
            ConfigManger.DefaultOptions)!;

        Assert.AreEqual(ActionSurface.Home | ActionSurface.Search | ActionSurface.QuickMenu | ActionSurface.Scenario,
            scenario.Definition.Surfaces);
    }

    [TestMethod]
    [DataRow("success")]
    [DataRow("failure")]
    [DataRow("cancel")]
    public async Task Run_ProcessedImageReleasedButEntryAndPreviewSurvive(string outcome)
    {
        using var scenario = NewScenario();
        using var input = new Mat(12, 24, MatType.CV_8UC4, Scalar.White);
        using var cancellation = new CancellationTokenSource();
        var previous = ServiceManager.Services;
        using var services = CreateServices();
        ServiceManager.Services = services;
        try
        {
            var start = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
            var entry = new ConnectorItem { Source = start, BindingName = "capture", ConnectorType = ConnectorType.Output,
                InputObject = new CustomScenarioValue(typeof(ScreenCaptureResult), null!) };
            start.ScenarioMethod = new ScenarioMethod(ScenarioMethodType.Default);
            start.Input.Clear();
            start.Output.Add(entry);
            scenario.Nodes.Add(start);
            scenario.Nodes.Add(new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode());
            scenario.IsHaveInputValue = true;
            scenario.InputValue.Add("capture", new CustomScenarioValue(typeof(ScreenCaptureResult), null!));
            var method = typeof(OpenCvNodes).GetMethod(nameof(OpenCvNodes.Grayscale))!;
            var plugin = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } };
            var gray = new ScenarioMethod(method, plugin, method.GetCustomAttribute<ScenarioMethodAttribute>()!,
                ScenarioMethodType.PluginMethod, services).GenerateNode();
            scenario.Nodes.Add(gray);
            scenario.Connections.Add(new ConnectionItem { Source = entry, Target = gray.Input[1] });
            Mat? result = null;
            gray.Output[1].PropertyChanged += (_, e) => {
                if (e.PropertyName != nameof(ConnectorItem.Preview) || gray.Output[1].Preview == null) return;
                result = ((ScreenCaptureResult)gray.Output[1].RuntimeValue!).Source;
                if (outcome == "cancel") cancellation.Cancel();
                if (outcome == "failure") throw new InvalidOperationException("downstream failure");
            };
            var run = scenario.RunAsync(new Dictionary<string, object?> { ["capture"] = new ScreenCaptureResult { Source = input } }, cancellation.Token);
            if (outcome == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() => run);
            else if (outcome == "failure") await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => run);
            else await run;
            Assert.IsNotNull(result);
            Assert.IsTrue(result.IsDisposed);
            Assert.IsFalse(input.IsDisposed);
            using var preview = OpenCvSharp.Cv2.ImDecode(gray.Output[1].Preview!.Thumbnail!, OpenCvSharp.ImreadModes.Unchanged);
            Assert.AreEqual(24, preview.Width);
        }
        finally
        {
            CustomScenarioManger.CustomScenarios.Remove(scenario);
            File.Delete(KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid));
            ServiceManager.Services = previous;
        }
    }

    private static Kitopia.Desktop.Features.CustomScenario.CustomScenario NewScenario() => new()
    {
        Name = "persistence-test-" + Guid.NewGuid().ToString("N")
    };

    internal static ServiceProvider CreateServices() => new ServiceCollection()
        .AddSingleton<OpenCvNodes>()
        .AddSingleton<IPluginManger, PluginMangerService>()
        .AddSingleton<PluginCore.Notifications.INotificationService, SilentNotificationService>()
        .AddSingleton<ActionRegistry>()
        .AddSingleton<IActionRegistry>(provider => provider.GetRequiredService<ActionRegistry>())
        .BuildServiceProvider();

    private sealed class CapturePicker(Mat image, bool cancel) : IScreenCaptureWindow
    {
        public int Calls { get; private set; }
        public void RequestUserSelectScreenBytes(Action<ScreenCaptureResult> action, Action canceled)
        {
            Calls++;
            if (cancel) canceled();
            else action(new ScreenCaptureResult { Source = image });
        }
        public void CaptureScreen() => throw new NotSupportedException();
        public void RequestUserSelectScreenInfo(Action<ScreenCaptureInfo> action) => throw new NotSupportedException();
        public Task<ScreenCaptureInfo> GetScreenCaptureInfo() => throw new NotSupportedException();
    }

    private sealed class SilentNotificationService : PluginCore.Notifications.INotificationService
    {
        public PluginCore.Notifications.NotificationSeverity? LastSeverity { get; private set; }
        public Task NotifyAsync(string title, string body,
            PluginCore.Notifications.NotificationSeverity severity = PluginCore.Notifications.NotificationSeverity.Info)
        {
            LastSeverity = severity;
            return Task.CompletedTask;
        }
        public Task NotifyAsync(PluginCore.Notifications.NotificationMessage message)
        {
            LastSeverity = message.Severity;
            return Task.CompletedTask;
        }
        public PluginCore.Notifications.INotificationProgress StartProgress(string title, string body,
            PluginCore.Notifications.NotificationSeverity severity = PluginCore.Notifications.NotificationSeverity.Info,
            double initialPercent = 0, bool isIndeterminate = false) => null!;
    }
}
