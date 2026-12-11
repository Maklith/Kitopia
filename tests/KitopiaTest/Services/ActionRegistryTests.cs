using Avalonia.Headless;
using PluginCore.CustomScenario;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace KitopiaTest.Services;

[TestClass]
public sealed class ActionRegistryTests
{
    [TestMethod]
    [DataRow(ActionOrigin.Home, ActionSurface.Home)]
    [DataRow(ActionOrigin.Search, ActionSurface.Search)]
    [DataRow(ActionOrigin.QuickMenu, ActionSurface.QuickMenu)]
    [DataRow(ActionOrigin.Explorer, ActionSurface.Explorer)]
    [DataRow(ActionOrigin.Scenario, ActionSurface.Scenario)]
    [DataRow(ActionOrigin.ScreenCapture, ActionSurface.ScreenCapture)]
    [DataRow(ActionOrigin.HotKey, ActionSurface.Search)]
    [DataRow(ActionOrigin.Startup, ActionSurface.Explorer)]
    public async Task Execute_RejectsOriginsOutsideDeclaredSurfaces(ActionOrigin origin, ActionSurface surfaces)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var action = new TestAction("test/surface", surfaces: surfaces);
        using var registration = registry.Register(action);

        await registry.ExecuteAsync(action.Definition.Id, new(origin));
        var otherOrigin = origin == ActionOrigin.Scenario ? ActionOrigin.Explorer : ActionOrigin.Scenario;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => registry.ExecuteAsync(
            action.Definition.Id, new(otherOrigin)).AsTask());
        Assert.AreEqual(1, action.Executions);
    }

    [TestMethod]
    public async Task Execute_NoSurfaceOrUnknownOrigin_IsRejectedBeforeAvailability()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var hidden = new TestAction("test/hidden", surfaces: ActionSurface.None);
        var visible = new TestAction("test/visible", surfaces: ActionSurface.Search);
        using var hiddenRegistration = registry.Register(hidden);
        using var visibleRegistration = registry.Register(visible);
        foreach (var origin in Enum.GetValues<ActionOrigin>())
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => registry.ExecuteAsync(
                hidden.Definition.Id, new(origin)).AsTask());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => registry.ExecuteAsync(
            visible.Definition.Id, new((ActionOrigin)int.MaxValue)).AsTask());
        Assert.AreEqual(0, hidden.AvailabilityChecks);
        Assert.AreEqual(0, visible.AvailabilityChecks);
        Assert.AreEqual(0, hidden.Executions);
        Assert.AreEqual(0, visible.Executions);
    }

    [TestMethod]
    public void Register_DuplicateIdIsRejectedWithoutReplacingOriginalOrNotifying()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var notifications = 0;
        registry.ActionsChanged += (_, _) => notifications++;
        var original = new TestAction("test/shared");
        using var registration = registry.Register(original);

        Assert.ThrowsExactly<InvalidOperationException>(() => registry.Register(new TestAction("test/shared")));

        Assert.AreSame(original, registry.Find("test/shared"));
        Assert.HasCount(1, registry.GetActions());
        Assert.AreEqual(1, notifications);
    }

    [TestMethod]
    public void Dispose_StaleTokenDoesNotRemoveReplacementAndIsIdempotent()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var notifications = 0;
        registry.ActionsChanged += (_, _) => notifications++;
        var stale = registry.Register(new TestAction("test/shared"));
        Assert.IsTrue(registry.Unregister("test/shared"));
        var replacement = new TestAction("test/shared");
        var current = registry.Register(replacement);

        stale.Dispose();
        stale.Dispose();
        Assert.AreSame(replacement, registry.Find("test/shared"));
        Assert.AreEqual(3, notifications);
        current.Dispose();
        current.Dispose();
        Assert.IsNull(registry.Find("test/shared"));
        Assert.AreEqual(4, notifications);
        Assert.IsFalse(registry.Unregister("test/shared"));
        Assert.AreEqual(4, notifications);
    }

    [TestMethod]
    public void GetActions_FiltersIntersectingSurfacesAndOrdersByOrderThenName()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        using var hidden = registry.Register(new TestAction("test/hidden", surfaces: ActionSurface.None));
        using var search = registry.Register(new TestAction("test/search", "B", 10, ActionSurface.Search));
        using var shared = registry.Register(new TestAction("test/shared", "A", 10, ActionSurface.Home | ActionSurface.Search));
        using var home = registry.Register(new TestAction("test/home", "Z", 1, ActionSurface.Home));

        CollectionAssert.AreEqual(new[] { "test/shared", "test/search" },
            registry.GetActions(ActionSurface.Search).Select(action => action.Definition.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "test/home", "test/shared" },
            registry.GetActions(ActionSurface.Home).Select(action => action.Definition.Id).ToArray());
        Assert.HasCount(3, registry.GetActions(ActionSurface.Home | ActionSurface.Search));
        Assert.HasCount(4, registry.GetActions());
        Assert.IsEmpty(registry.GetActions(ActionSurface.ScreenCapture));
    }

    [TestMethod]
    public async Task Execute_UnknownOrUnavailableActionDoesNotExecute()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var action = new TestAction("test/unavailable") { Availability = ActionAvailability.Unavailable("model missing") };
        using var registration = registry.Register(action);

        await Assert.ThrowsExactlyAsync<KeyNotFoundException>(() => registry.ExecuteAsync("test/missing", new(ActionOrigin.Search)).AsTask());
        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            registry.ExecuteAsync(action.Definition.Id, new(ActionOrigin.Search)).AsTask());
        Assert.AreEqual("model missing", exception.Message);
        Assert.AreEqual(0, action.Executions);
    }

    [TestMethod]
    [DataRow(ActionInputType.Text, "text")]
    [DataRow(ActionInputType.Files, "files")]
    [DataRow(ActionInputType.Image, "image")]
    [DataRow(ActionInputType.ScreenCapture, "capture")]
    [DataRow(ActionInputType.Window, "sourceWindow")]
    [DataRow(ActionInputType.SearchItem, "item")]
    public async Task Execute_MissingRequiredOrWrongTypeRejectsBeforeAction(ActionInputType type, string name)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var action = new TestAction("test/input", surfaces: ActionSurface.Scenario,
            inputs: [new(name, type, Required: true)]);
        using var registration = registry.Register(action);

        foreach (var values in new Dictionary<string, object?>[] { [], new() { [name] = 42 } })
        {
            var exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => registry.ExecuteAsync(
                action.Definition.Id, new(ActionOrigin.Scenario, values)).AsTask());
            StringAssert.Contains(exception.Message, name);
        }
        Assert.AreEqual(0, action.Executions);
    }

    [TestMethod]
    public async Task Execute_EmptyInputsAndTooManyFilesAreRejectedButOneFileIsForwarded()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var action = new TestAction("test/file", surfaces: ActionSurface.Explorer | ActionSurface.Scenario,
            inputs: [new("files", ActionInputType.Files, Required: true)]);
        using var registration = registry.Register(action);
        foreach (var files in new string[][] { [], ["a", "b"] })
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => registry.ExecuteAsync(action.Definition.Id,
                new(ActionOrigin.Scenario, new Dictionary<string, object?> { ["files"] = files })).AsTask());
        Assert.AreEqual(0, action.Executions);
        string[] selected = ["a"];
        await registry.ExecuteAsync(action.Definition.Id,
            new(ActionOrigin.Explorer, new Dictionary<string, object?> { ["files"] = selected }, "query"));
        Assert.AreSame(selected, action.Context!.GetValue("files"));
        Assert.AreEqual(ActionOrigin.Explorer, action.Context.Origin);
        Assert.AreEqual("query", action.Context.Query);
        Assert.AreEqual(1, action.Executions);
    }

    [TestMethod]
    [DataRow(ActionOrigin.Scenario)]
    [DataRow(ActionOrigin.QuickMenu)]
    [DataRow(ActionOrigin.Explorer)]
    [DataRow(ActionOrigin.ScreenCapture)]
    [DataRow(ActionOrigin.Startup)]
    public async Task Execute_NoninteractiveOriginNeverRequestsMissingFiles(ActionOrigin origin)
    {
        var picker = new RecordingPicker();
        using var services = new ServiceCollection().AddSingleton<IFeatureFilePicker>(picker).BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var action = new TestAction("test/request", surfaces: ActionSurface.Scenario | ActionSurface.QuickMenu |
            ActionSurface.Explorer | ActionSurface.ScreenCapture | ActionSurface.Search,
            inputs: [new("files", ActionInputType.Files, Required: true, RequestIfMissing: true)]);
        using var registration = registry.Register(action);

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => registry.ExecuteAsync(action.Definition.Id, new(origin)).AsTask());

        Assert.AreEqual(0, picker.Calls);
        Assert.AreEqual(0, action.Executions);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task Execute_HomeScenarioFileInput_UsesExistingFilePicker()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MouseHotKeyTests));
        await session.Dispatch(async () =>
        {
            using var scenario = new Kitopia.Desktop.Features.CustomScenario.CustomScenario { IsHaveInputValue = true };
            scenario.InputValue.Add("selectedFiles", new CustomScenarioValue(typeof(string[]), null!));
            string[] files = ["first.txt", "second.txt"];
            var picker = new RecordingPicker { Files = files };
            using var services = new ServiceCollection().AddSingleton<IFeatureFilePicker>(picker).BuildServiceProvider();
            var registry = new ActionRegistry(services);
            var action = new TestAction("test/home-files", surfaces: ActionSurface.Home, inputs: scenario.Definition.Inputs);
            using var registration = registry.Register(action);

            await registry.ExecuteAsync(action.Definition.Id, new ActionContext(ActionOrigin.Home));

            Assert.AreEqual(1, picker.Calls);
            Assert.AreEqual(1, action.Executions);
            Assert.AreSame(files, action.Context!.GetValue("selectedFiles"));
            Assert.IsTrue(action.Definition.Inputs.Single().Multiple);
            return true;
        }, CancellationToken.None);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task Execute_HomeActionWithIndependentImageInputs_CollectsAndDisposesBothImages()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MouseHotKeyTests));
        await session.Dispatch(async () =>
        {
            using var first = new OpenCvSharp.Mat(4, 4, OpenCvSharp.MatType.CV_8UC4, OpenCvSharp.Scalar.Black);
            using var second = first.Clone();
            var picker = new ImagePicker(new Queue<OpenCvSharp.Mat>([first, second]));
            using var services = new ServiceCollection().AddSingleton<IScreenCaptureWindow>(picker).BuildServiceProvider();
            var registry = new ActionRegistry(services);
            var action = new TestAction("test/compare", surfaces: ActionSurface.Home,
                inputs: [new("first", ActionInputType.Image, Required: true, RequestIfMissing: true),
                    new("second", ActionInputType.Image, Required: true, RequestIfMissing: true)])
            {
                Run = (_, _) =>
                {
                    Assert.IsFalse(first.IsDisposed);
                    Assert.IsFalse(second.IsDisposed);
                    return ValueTask.CompletedTask;
                }
            };
            using var registration = registry.Register(action);

            await registry.ExecuteAsync(action.Definition.Id, new(ActionOrigin.Home));

            Assert.AreSame(first, action.Context!.GetValue("first"));
            Assert.AreSame(second, action.Context.GetValue("second"));
            Assert.IsTrue(first.IsDisposed);
            Assert.IsTrue(second.IsDisposed);
            return true;
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task Execute_AsynchronousFailureReachesCallerWithoutCompletingEarly()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var action = new TestAction("test/failure", surfaces: ActionSurface.Scenario) { Run = (_, _) => new ValueTask(completion.Task) };
        using var registration = registry.Register(action);
        var execution = registry.ExecuteAsync(action.Definition.Id, new(ActionOrigin.Scenario)).AsTask();
        Assert.IsFalse(execution.IsCompleted);
        var failure = new IOException("async failure");
        completion.SetException(failure);

        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<IOException>(() => execution));
    }

    [TestMethod]
    public async Task Execute_CancellationBeforeAndDuringExecutionReachesCaller()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var action = new TestAction("test/cancel", surfaces: ActionSurface.Scenario)
        {
            Run = (_, token) => new ValueTask(Task.Delay(Timeout.Infinite, token))
        };
        using var registration = registry.Register(action);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => registry.ExecuteAsync(action.Definition.Id,
            new(ActionOrigin.Scenario), cancelled.Token).AsTask());
        Assert.AreEqual(0, action.Executions);
        using var cancellation = new CancellationTokenSource();
        var execution = registry.ExecuteAsync(action.Definition.Id, new(ActionOrigin.Scenario), cancellation.Token).AsTask();
        Assert.IsFalse(execution.IsCompleted);
        Assert.AreEqual(cancellation.Token, action.Token);
        cancellation.Cancel();
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => execution);
        Assert.AreEqual(cancellation.Token, error.CancellationToken);
        Assert.AreEqual(1, action.Executions);
    }

    private sealed class ImagePicker(Queue<OpenCvSharp.Mat> images) : IScreenCaptureWindow
    {
        public void RequestUserSelectScreenBytes(Action<ScreenCaptureResult> action, Action canceled) =>
            action(new ScreenCaptureResult { Source = images.Dequeue() });

        public void CaptureScreen() => throw new NotSupportedException();
        public void RequestUserSelectScreenInfo(Action<ScreenCaptureInfo> action) => throw new NotSupportedException();
        public Task<ScreenCaptureInfo> GetScreenCaptureInfo() => throw new NotSupportedException();
    }

    private sealed class RecordingPicker : IFeatureFilePicker
    {
        public int Calls { get; private set; }
        public IReadOnlyList<string>? Files { get; init; }
        public Task<IReadOnlyList<string>> PickFoldersAsync(string title, bool allowMultiple, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new AssertFailedException("Noninteractive origins must never open a picker.");
        }

        public Task<IReadOnlyList<string>> PickFilesAsync(string title, bool allowMultiple, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Files is not null) return Task.FromResult(Files);
            throw new AssertFailedException("Noninteractive origins must never open a picker.");
        }
    }

    private sealed class TestAction(string id, string name = "Test", int order = 0,
        ActionSurface surfaces = ActionSurface.Search, IReadOnlyList<ActionInputDefinition>? inputs = null) : IAction
    {
        public ActionDefinition Definition { get; } = new()
        {
            Id = id, Name = name, Description = "Test action", Category = "Tests", IconSymbol = 1,
            Order = order, Surfaces = surfaces, Inputs = inputs ?? []
        };
        public ActionAvailability Availability { get; init; } = ActionAvailability.Available;
        public Func<ActionContext, CancellationToken, ValueTask>? Run { get; init; }
        public int Executions { get; private set; }
        public ActionContext? Context { get; private set; }
        public CancellationToken Token { get; private set; }
        public int AvailabilityChecks { get; private set; }
        public ActionAvailability GetAvailability(ActionContext context)
        {
            AvailabilityChecks++;
            return Availability;
        }
        public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            Executions++;
            Context = context;
            Token = cancellationToken;
            return Run?.Invoke(context, cancellationToken) ?? ValueTask.CompletedTask;
        }
    }
}
