using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Headless;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.CustomScenario;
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
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MouseHotKeyTests));
        await session.Dispatch(async () =>
        {
            var editor = new TaskEditorViewModel();
            var scenario = editor.Scenario;
            var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
            using var image = new Mat(4, 4, MatType.CV_8UC4, Scalar.Black);
            var picker = new CapturePicker(image, cancel);
            var previousServices = ServiceManager.Services;
            using var provider = new ServiceCollection()
                .AddSingleton<IPluginManger, PluginMangerService>()
                .AddSingleton<IToastService, SilentToastService>()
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
                Assert.AreEqual(typeof(Mat), loaded.InputValue["image"].SerializeType);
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
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task Editor_ReopenSavedScenario_DeselectEntryRemovesOnlyItsAutoCreatedInputs()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MouseHotKeyTests));
        await session.Dispatch(async () =>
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
                editor.SaveCustomScenarioCommand.Execute(null);
                CustomScenarioManger.CustomScenarios.Remove(original);
                CustomScenarioManger.Load(new FileInfo(path));
                var loaded = CustomScenarioManger.CustomScenarios.Single(item => item.Uuid == original.Uuid);
                reopenedEditor.Load(loaded);
                var screenshot = reopenedEditor.ActionSurfaceOptions.Single(option => option.Surface == ActionSurface.ScreenCapture);
                Assert.IsTrue(screenshot.IsSelected);
                Assert.AreEqual(typeof(ScreenCaptureResult), loaded.InputValue["capture"].SerializeType);

                screenshot.IsSelected = false;

                CollectionAssert.AreEqual(new[] { "region" }, reopenedEditor.InputValues.Keys.ToArray());
                CollectionAssert.AreEquivalent(new[] { "region", "capture" }, loaded.InputValue.Keys.ToArray());
                CollectionAssert.AreEqual(new[] { "capture" }, loaded.AutoCreatedInputNames.ToArray());
                Assert.IsTrue(reopenedEditor.IsModified);
                await loaded.RunAsync(new Dictionary<string, object?>
                {
                    ["region"] = image,
                    ["capture"] = new ScreenCaptureResult { Source = image }
                });
                using var persisted = JsonSerializer.Deserialize<Kitopia.Desktop.Features.CustomScenario.CustomScenario>(
                    File.ReadAllText(path), ConfigManger.DefaultOptions)!;
                Assert.AreEqual(ActionSurface.Home | ActionSurface.Scenario | ActionSurface.ScreenCapture, persisted.ActionSurfaces);
                CollectionAssert.AreEquivalent(new[] { "region", "capture" }, persisted.InputValue.Keys.ToArray());
                Assert.AreNotEqual(default, loaded.LastRun);

                reopenedEditor.SaveCustomScenarioCommand.Execute(null);

                Assert.IsFalse(reopenedEditor.IsModified);
                Assert.AreEqual(ActionSurface.Home | ActionSurface.Scenario, loaded.ActionSurfaces);
                CollectionAssert.AreEqual(new[] { "region" }, loaded.InputValue.Keys.ToArray());
                Assert.IsEmpty(loaded.AutoCreatedInputNames);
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
        }, CancellationToken.None);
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

    private static Kitopia.Desktop.Features.CustomScenario.CustomScenario NewScenario() => new()
    {
        Name = "persistence-test-" + Guid.NewGuid().ToString("N")
    };

    private static ServiceProvider CreateServices() => new ServiceCollection()
        .AddSingleton<IPluginManger, PluginMangerService>()
        .AddSingleton<IToastService, SilentToastService>()
        .AddSingleton<IActionRegistry, ActionRegistry>()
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

    private sealed class SilentToastService : IToastService
    {
        public void Init() { }
        public Task Show(string header, string text, NotificationType notificationType = NotificationType.Information,
            Window? dialogWindow = null) => Task.CompletedTask;
        public Task Show(ToastRequest request, Window? dialogWindow = null) => Task.CompletedTask;
        public IToastProgressHandle ShowProgress(string header, string text, NotificationType notificationType,
            double initialProgress = 0, bool isIndeterminate = false) => null!;
        public bool HasUnreadSuppressedNotifications() => false;
        public bool TryOpenLatestSuppressedNotification() => false;
        public bool ShowSuppressedNotificationCenter() => false;
        public void ClearUnreadSuppressedNotifications() { }
        public void Unregister() { }
    }
}
