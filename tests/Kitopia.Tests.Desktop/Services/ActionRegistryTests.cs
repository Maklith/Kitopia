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
    public void ActionsChanged_ThrowingSubscriber_DeliversTokenAndNotifiesRemainingSubscribers()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var action = new TestAction("test/throwing");
        var changes = new List<IAction?>();
        registry.ActionsChanged += (_, _) => throw new InvalidOperationException("subscriber");
        registry.ActionsChanged += (_, _) => changes.Add(registry.Find(action.Definition.Id));

        var stale = registry.Register(action);
        Assert.IsTrue(registry.Unregister(action.Definition.Id));
        var current = registry.Register(action);
        stale.Dispose();
        Assert.AreSame(action, registry.Find(action.Definition.Id));
        current.Dispose();
        Assert.IsNull(registry.Find(action.Definition.Id));
        CollectionAssert.AreEqual(new IAction?[] { action, null, action, null }, changes);
    }

    [TestMethod]
    public async Task Stop_PluginAction_CancelsAndDrainsWithoutAdmittingNewExecutions()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var calls = new PluginCalls();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var action = new TestAction("test/drain")
        {
            Run = async (_, cancellationToken) =>
            {
                using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
                Assert.IsFalse(await PluginManager.EnablePluginAsync("nested-operation"));
                await finished.Task;
            }
        };
        using var token = registry.Register(action, calls);
        var execution = registry.ExecuteAsync(action.Definition.Id, new(ActionOrigin.Search)).AsTask();
        Assert.IsFalse(ActionRegistry.IsExecutingPluginAction);
        var drain = calls.StopAsync();
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(drain.IsCompleted);
            Assert.IsNull(registry.Find(action.Definition.Id));
            Assert.IsEmpty(registry.GetActions());
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() =>
                registry.ExecuteAsync(action.Definition.Id, new(ActionOrigin.Search)).AsTask());
        }
        finally { finished.TrySetResult(); }
        await execution;
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, action.Executions);
    }

    [TestMethod]
    [DataRow("all")]
    [DataRow("filtered")]
    [DataRow("suggestions")]
    public async Task Stop_BlockedDefinitionGetter_DrainsAndDiscardsStaleRegistration(string query)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var calls = new PluginCalls();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var action = new TestAction("test/getter")
        {
            ReadDefinition = () => Assert.IsTrue(ActionRegistry.IsExecutingPluginAction),
            Suggestions = () => throw new AssertFailedException("Stopped plugin must not be enumerated.")
        };
        using var registration = registry.Register(action, calls);
        var reads = 0;
        action.ReadDefinition = () =>
        {
            Interlocked.Increment(ref reads);
            entered.TrySetResult(ActionRegistry.IsExecutingPluginAction);
            Assert.IsTrue(release.Wait(TimeSpan.FromSeconds(10)));
        };
        var lookup = Task.Run(() => query == "suggestions"
            ? ActionRegistry.GetSearchSuggestions(registry, new(ActionOrigin.Search)).Count()
            : registry.GetActions(query == "all" ? ActionSurface.None : ActionSurface.Search).Count);
        Task drain;
        try
        {
            var scoped = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            drain = calls.StopAsync();
            Assert.IsFalse(drain.IsCompleted);
            Assert.IsTrue(scoped);
            Assert.IsEmpty(registry.GetActions());
            Assert.IsNull(registry.Find("test/getter"));
        }
        finally { release.Set(); }
        Assert.AreEqual(0, await lookup.WaitAsync(TimeSpan.FromSeconds(5)));
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, reads);
    }

    [TestMethod]
    public async Task RetainedPluginAction_AfterStop_OnlyExposesMetadataWithoutInvokingPlugin()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var calls = new PluginCalls();
        var inputs = new PluginInputs();
        var action = new TestAction("test/retained", inputs: inputs)
        {
            ReadDefinition = () => Assert.IsTrue(ActionRegistry.IsExecutingPluginAction),
            Suggestions = () => throw new AssertFailedException("Stopped plugin must not be enumerated.")
        };
        using var registration = registry.Register(action, calls);
        var row = registry.GetActions().Single();
        var lookup = registry.Find("test/retained");
        Assert.IsNotNull(lookup);
        Assert.AreEqual(typeof(TestAction), ActionRegistry.ImplementationType(lookup));
        await calls.StopAsync();
        action.ReadDefinition = () => throw new AssertFailedException("Stopped plugin must not be invoked.");
        Assert.AreEqual("test/retained", lookup.Definition.Id);
        Assert.AreEqual("test/retained", row.Definition.Id);
        Assert.AreEqual("text", row.Definition.Inputs.Single().Name);
        Assert.IsFalse(row.GetAvailability(new(ActionOrigin.Search)).IsAvailable);
        Assert.IsEmpty(row.GetSuggestions(new(ActionOrigin.Search)));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => row.ExecuteAsync(new(ActionOrigin.Search)).AsTask());
    }

    [TestMethod]
    public async Task SearchSuggestions_ConsumerPaused_DoesNotHoldPluginLeaseOrReadDefinitionAgain()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var calls = new PluginCalls();
        var iconCalls = 0;
        var action = new TestAction("test/icon")
        {
            Suggestions = () => [new ActionSuggestion("icon", GetIconAction: _ =>
            {
                Assert.IsTrue(ActionRegistry.IsExecutingPluginAction);
                iconCalls++;
                return null;
            }), new ActionSuggestion("second")]
        };
        using var registration = registry.Register(action, calls);
        var reads = 0;
        action.ReadDefinition = () =>
        {
            Assert.IsTrue(ActionRegistry.IsExecutingPluginAction);
            reads++;
        };
        using var suggestions = ActionRegistry.GetSearchSuggestions(registry, new(ActionOrigin.Search)).GetEnumerator();
        Assert.IsTrue(suggestions.MoveNext());
        Assert.IsFalse(ActionRegistry.IsExecutingPluginAction);
        Assert.AreSame(action, suggestions.Current.Action);
        Assert.AreEqual("test/icon", suggestions.Current.Definition.Id);
        Assert.AreEqual(1, reads);
        var getIcon = suggestions.Current.Suggestion.GetIconAction!;
        var item = new SearchViewItem { ItemDisplayName = "icon" };
        getIcon(item);
        Assert.AreEqual(1, iconCalls);
        await calls.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(suggestions.MoveNext());
        Assert.IsNull(getIcon(item));
        Assert.AreEqual(1, iconCalls);
    }

    [TestMethod]
    public async Task SearchSuggestions_RetainedRow_ReleasesIconClosureWhenPluginUnregisters()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var calls = new PluginCalls();
        WeakReference? target = null;
        IEnumerable<ActionSuggestion> Suggestions()
        {
            var pluginState = new object();
            target = new WeakReference(pluginState);
            return [new ActionSuggestion("icon", GetIconAction: _ =>
            {
                GC.KeepAlive(pluginState);
                return null;
            })];
        }
        using var registration = registry.Register(new TestAction("test/retained-icon") { Suggestions = Suggestions }, calls);
        var row = ActionRegistry.GetSearchSuggestions(registry, new(ActionOrigin.Search)).Single().Suggestion;
        Assert.IsNotNull(target);
        GC.Collect();
        Assert.IsTrue(target.IsAlive);
        await calls.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        registration.Dispose();
        // A retired ConditionalWeakTable container releases its dependent handles during finalization.
        for (var i = 0; i < 4 && target.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.IsFalse(target.IsAlive);
        Assert.IsNull(row.GetIconAction!(new SearchViewItem { ItemDisplayName = row.DisplayName }));
    }

    [TestMethod]
    public async Task Stop_PluginSuggestions_DrainsEnumeratorAndRejectsLateIconsAndNewEnumerations()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        var calls = new PluginCalls();
        using var release = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ActionSuggestion? first = null;
        var disposed = false;
        var enumerations = 0;
        IEnumerable<ActionSuggestion> Suggestions()
        {
            enumerations++;
            try
            {
                Assert.IsTrue(ActionRegistry.IsExecutingPluginAction);
                yield return new ActionSuggestion("buffered");
                blocked.SetResult();
                Assert.IsTrue(release.Wait(TimeSpan.FromSeconds(10)));
                yield return new ActionSuggestion("late");
            }
            finally { disposed = true; }
        }

        using var firstRegistration = registry.Register(new TestAction("test/first", order: -1)
        {
            Suggestions = () => [new ActionSuggestion("first", GetIconAction: _ => throw new AssertFailedException())]
        }, calls);
        using var registration = registry.Register(new TestAction("test/suggestions") { Suggestions = Suggestions }, calls);
        var context = new ActionContext(ActionOrigin.Search);
        var search = Task.Run(() =>
        {
            foreach (var (_, _, suggestion) in ActionRegistry.GetSearchSuggestions(registry, context))
            {
                Assert.AreEqual("first", suggestion.DisplayName);
                Assert.IsNull(first);
                first = suggestion;
            }
            Assert.IsFalse(ActionRegistry.IsExecutingPluginAction);
        });
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(first);
        var drain = calls.StopAsync();
        try
        {
            Assert.IsFalse(drain.IsCompleted);
            Assert.IsEmpty(ActionRegistry.GetSearchSuggestions(registry, context));
            Assert.IsNull(first.GetIconAction!(new SearchViewItem { ItemDisplayName = first.DisplayName }));
        }
        finally { release.Set(); }
        await Task.WhenAll(search, drain).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(disposed);
        Assert.AreEqual(1, enumerations);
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
    [DoNotParallelize]
    public Task GetActions_ScenarioSurfacesChange_ReevaluatesDefinitionWithoutReregistering() =>
        HeadlessTest.RunAsync(() =>
        {
            using var services = new ServiceCollection().BuildServiceProvider();
            var registry = new ActionRegistry(services);
            using var scenario = new Kitopia.Desktop.Features.CustomScenario.CustomScenario { ActionSurfaces = ActionSurface.Home };
            using var token = registry.Register(scenario);
            Assert.AreSame(scenario, registry.GetActions(ActionSurface.Home).Single());
            Assert.IsEmpty(registry.GetActions(ActionSurface.Search));
            scenario.ActionSurfaces = ActionSurface.Search;
            Assert.IsEmpty(registry.GetActions(ActionSurface.Home));
            Assert.AreSame(scenario, registry.GetActions(ActionSurface.Search).Single());
        });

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
        await HeadlessTest.RunAsync(async () =>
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
        });
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task Execute_HomeActionWithIndependentImageInputs_CollectsAndDisposesBothImages()
    {
        await HeadlessTest.RunAsync(async () =>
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
        });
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

    private sealed class PluginInputs : IReadOnlyList<ActionInputDefinition>
    {
        public int Count => 1;
        public ActionInputDefinition this[int index]
        {
            get
            {
                Assert.IsTrue(ActionRegistry.IsExecutingPluginAction, "Input access requires a plugin lease.");
                return index == 0 ? new("text", ActionInputType.Text) : throw new ArgumentOutOfRangeException(nameof(index));
            }
        }
        public IEnumerator<ActionInputDefinition> GetEnumerator()
        {
            yield return this[0];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class TestAction(string id, string name = "Test", int order = 0,
        ActionSurface surfaces = ActionSurface.Search, IReadOnlyList<ActionInputDefinition>? inputs = null) : IAction
    {
        public Action? ReadDefinition { get; set; }
        public ActionDefinition Definition
        {
            get
            {
                ReadDefinition?.Invoke();
                return _definition;
            }
        }
        private readonly ActionDefinition _definition = new()
        {
            Id = id, Name = name, Description = "Test action", Category = "Tests", IconSymbol = 1,
            Order = order, Surfaces = surfaces, Inputs = inputs ?? []
        };
        public ActionAvailability Availability { get; init; } = ActionAvailability.Available;
        public Func<IEnumerable<ActionSuggestion>>? Suggestions { get; init; }
        public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context) => Suggestions?.Invoke() ?? [];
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
