using System.Numerics;
using System.Text.Json;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioCollectionTests
{
    [TestMethod]
    public async Task ForEach_PaletteRoundTrip_PreservesFilterAndDiscardsRuntimeResults()
    {
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IPluginManger, PluginMangerService>().BuildServiceProvider();
        ServiceManager.Services = services;
        try
        {
            using var graph = ScenarioGraphEditing.Create();
            var loop = AddLoop(graph, ["a.txt", "b.txt", "a.txt"]);
            var collector = Add(graph, ScenarioMethodType.Collect);
            var match = Add(graph, ScenarioMethodType.Equal);
            var constant = (ScenarioMethodNode)ScenarioMethodCategoryGroup.ForEditor(null, graph)
                .Childrens["lang.kitopia.scenarios.base_types"].Methods.Values.Single(node => node.Input[0].BindingName == "filePath").Copy();
            constant.Input[0].InputObject.Value = "a.txt";
            graph.Nodes.Add(constant);
            Connect(graph, loop.Output[1], match.Input[1]);
            Connect(graph, constant.Output[0], match.Input[2]);
            Connect(graph, match.Output[0], collector.Input[2]);
            Connect(graph, loop.Output[1], collector.Input[1]);
            loop.Output[4].InputObject.Value = new[] { "transient" };
            var json = JsonSerializer.Serialize(graph, ConfigManger.DefaultOptions);
            Assert.DoesNotContain("transient", json);
            using var loaded = JsonSerializer.Deserialize<Scenario>(json, ConfigManger.DefaultOptions)!;
            var restored = loaded.Nodes.OfType<ScenarioMethodNode>().Single(node =>
                node.ScenarioMethod is { Type: ScenarioMethodType.ForEach });
            Assert.IsTrue(loaded.VerifyGraph());
            await loaded.ExecutePhaseAsync(loaded.Nodes[0], new(), CancellationToken.None);
            CollectionAssert.AreEqual(new[] { "a.txt", "a.txt" }, ((IReadOnlyList<string>)restored.Output[4].RuntimeValue!).ToArray());
        }
        finally
        {
            ServiceManager.Services = previous;
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(257)]
    public async Task ForEach_AsyncMap_AwaitsEachItemThenContinuesOnce(int count)
    {
        using var graph = ScenarioGraphEditing.Create();
        var items = Enumerable.Range(0, count).Select(i => $"{i % 5}.txt").ToArray();
        var loop = AddLoop(graph, items);
        var probe = new Probe();
        using var services = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var map = AddMap(graph, loop, services);
        var collector = Add(graph, ScenarioMethodType.Collect);
        Connect(graph, map.Output[1], collector.Input[1]);
        var done = new ScenarioMethod(typeof(Probe).GetMethod(nameof(Probe.Done))!, new PluginLocalInfo(),
            new ScenarioMethodAttribute("done"), ScenarioMethodType.PluginMethod, services).GenerateNode();
        graph.Nodes.Add(done);
        Connect(graph, loop.Output[3], done.Input[0]);
        Connect(graph, loop.Output[4], done.Input[1]);

        await graph.ExecutePhaseAsync(graph.Nodes[0], new(), CancellationToken.None);

        Assert.AreEqual(1, probe.Completions);
        Assert.AreEqual(count, probe.Calls);
        CollectionAssert.AreEqual(items.Select((item, index) => $"{index}/{item}").ToArray(), probe.Results);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ForEach_Interrupted_DoesNotPublishPartialResultsOrContinue(bool cancel)
    {
        using var graph = ScenarioGraphEditing.Create();
        using var source = new CancellationTokenSource();
        var probe = new Probe { Interrupt = cancel ? source.Cancel : () => throw new InvalidOperationException("map failure") };
        using var services = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var loop = AddLoop(graph, ["a", "b", "c"]);
        var map = AddMap(graph, loop, services);
        var collector = Add(graph, ScenarioMethodType.Collect);
        Connect(graph, map.Output[1], collector.Input[1]);
        var done = Add(graph, ScenarioMethodType.OneToTwo);
        Connect(graph, loop.Output[3], done.Input[0]);

        var run = graph.ExecutePhaseAsync(graph.Nodes[0], new(), source.Token);
        if (cancel) await Assert.ThrowsAsync<OperationCanceledException>(() => run);
        else
        {
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => run);
            Assert.AreEqual("map failure", error.Message);
            Assert.AreEqual(NodeStatus.Error, map.Status);
        }
        Assert.AreEqual(2, probe.Calls);
        Assert.IsNull(loop.Output[4].RuntimeValue);
        Assert.AreNotEqual(NodeStatus.Verified, done.Status);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task ForEach_ParallelFlowSuppliesCapturedValue_WaitsForEitherOrder(int loopBranch)
    {
        using var graph = ScenarioGraphEditing.Create();
        var loop = AddLoop(graph, ["first", "second"]);
        var split = Add(graph, ScenarioMethodType.OneToTwo);
        var collector = Add(graph, ScenarioMethodType.Collect);
        var source = new ScenarioMethod(ScenarioMethodType.VariableGet)
            { ValueName = "shared", ValueDataType = typeof(string) }.GenerateNode();
        graph.Values.Add("shared", new CustomScenarioValue(typeof(string), "ready"));
        graph.Nodes.Add(source);
        graph.Connections.Remove(graph.Connections.Single(c => c.Target == loop.Input[0]));
        Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], split.Input[0]);
        Connect(graph, split.Output[loopBranch], loop.Input[0]);
        Connect(graph, split.Output[1 - loopBranch], source.Input[0]);
        Connect(graph, loop.Output[0], collector.Input[0]);
        Connect(graph, source.Output[1], collector.Input[1]);
        Assert.IsEmpty(ScenarioGraphEditing.Validate(graph));
        await graph.ExecutePhaseAsync(graph.Nodes[0], new(), default);
        CollectionAssert.AreEqual(new[] { "ready", "ready" }, ((IReadOnlyList<string>)loop.Output[4].RuntimeValue!).ToArray());
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ForEach_ConditionalCapture_RequiresOnlySelectedInputs(bool collect, bool supply)
    {
        using var graph = ScenarioGraphEditing.Create();
        var loop = AddLoop(graph, ["first", "second"]);
        var split = Add(graph, ScenarioMethodType.OneToTwo);
        var body = Add(graph, ScenarioMethodType.Condition);
        var branch = Add(graph, ScenarioMethodType.Condition);
        body.Input[1].InputObject.IsSelf = branch.Input[1].InputObject.IsSelf = true;
        body.Input[1].InputObject.Value = collect;
        branch.Input[1].InputObject.Value = supply;
        var collector = Add(graph, ScenarioMethodType.Collect);
        var source = new ScenarioMethod(ScenarioMethodType.VariableGet)
            { ValueName = "shared", ValueDataType = typeof(string) }.GenerateNode();
        graph.Values.Add("shared", new CustomScenarioValue(typeof(string), "ready"));
        graph.Nodes.Add(source);
        graph.Connections.Remove(graph.Connections.Single(c => c.Target == loop.Input[0]));
        Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], split.Input[0]);
        Connect(graph, split.Output[0], loop.Input[0]);
        Connect(graph, split.Output[1], branch.Input[0]);
        Connect(graph, branch.Output[0], source.Input[0]);
        Connect(graph, loop.Output[0], body.Input[0]);
        Connect(graph, body.Output[0], collector.Input[0]);
        Connect(graph, source.Output[1], collector.Input[1]);
        Assert.IsEmpty(ScenarioGraphEditing.Validate(graph));

        var run = graph.ExecutePhaseAsync(graph.Nodes[0], new(), default);
        if (collect && !supply)
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => run);
            Assert.AreEqual(NodeStatus.Error, collector.Status);
            Assert.IsNull(loop.Output[4].RuntimeValue);
            return;
        }
        var executed = await run;
        Assert.AreEqual(supply, executed.Contains(source));
        CollectionAssert.AreEqual(collect ? new[] { "ready", "ready" } : Array.Empty<string>(),
            ((IReadOnlyList<string>)loop.Output[4].RuntimeValue!).ToArray());
    }

    [TestMethod]
    public async Task ForEach_ExternalDataDependency_IsEvaluatedOnceAndReusedAcrossItems()
    {
        using var graph = ScenarioGraphEditing.Create();
        var loop = AddLoop(graph, ["first", "second", "third"]);
        var probe = new Probe();
        using var services = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var source = new ScenarioMethod(typeof(Probe).GetMethod(nameof(Probe.Read))!, new PluginLocalInfo(),
            new ScenarioMethodAttribute("read"), ScenarioMethodType.PluginMethod, services).GenerateNode();
        graph.Nodes.Add(source);
        var collector = Add(graph, ScenarioMethodType.Collect);
        Connect(graph, loop.Output[0], collector.Input[0]);
        Connect(graph, source.Output[1], collector.Input[1]);

        var executed = await graph.ExecutePhaseAsync(graph.Nodes[0], new(), CancellationToken.None);

        Assert.AreEqual(1, probe.Calls);
        Assert.IsTrue(executed.Contains(source));
        CollectionAssert.AreEqual(new[] { "shared", "shared", "shared" }, ((IReadOnlyList<string>)loop.Output[4].RuntimeValue!).ToArray());
    }

    [TestMethod]
    public async Task ForEach_ConditionAndKnot_OnlyCollectsFromSelectedIterations()
    {
        using var graph = ScenarioGraphEditing.Create();
        var loop = AddLoop(graph, ["first", "second", "third"]);
        var condition = Add(graph, ScenarioMethodType.Condition);
        var equal = Add(graph, ScenarioMethodType.Equal);
        var collector = Add(graph, ScenarioMethodType.Collect);
        var knot = new KnotNodeViewModel();
        knot.Connector = new ConnectorItem { Source = knot, ConnectorType = ConnectorType.Both,
            InputObject = new CustomScenarioValue(typeof(string), null!) };
        graph.Nodes.Add(knot);
        equal.Input[2].InputObject.IsSelf = true;
        equal.Input[2].InputObject.Value = 1;
        Connect(graph, loop.Output[0], condition.Input[0]);
        Connect(graph, loop.Output[2], equal.Input[1]);
        Connect(graph, equal.Output[0], condition.Input[1]);
        Connect(graph, condition.Output[0], collector.Input[0]);
        Connect(graph, loop.Output[1], knot.Connector);
        Connect(graph, knot.Connector, collector.Input[1]);

        await graph.ExecutePhaseAsync(graph.Nodes[0], new(), CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "second" }, ((IReadOnlyList<string>)loop.Output[4].RuntimeValue!).ToArray());
    }

    [TestMethod]
    public async Task ForEach_NoCollector_ReleasesEachImageBeforeProcessingNextItem()
    {
        using var graph = ScenarioGraphEditing.Create();
        var loop = AddLoop(graph, ["first", "second", "third"]);
        var probe = new Probe();
        using var services = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var image = new ScenarioMethod(typeof(Probe).GetMethod(nameof(Probe.Image))!, new PluginLocalInfo(),
            new ScenarioMethodAttribute("image"), ScenarioMethodType.PluginMethod, services).GenerateNode();
        graph.Nodes.Add(image);
        Connect(graph, loop.Output[0], image.Input[0]);
        graph.IsRunning = true;
        try
        {
            await graph.ExecutePhaseAsync(graph.Nodes[0], new(), CancellationToken.None);
            Assert.AreEqual(3, probe.Calls);
            Assert.IsTrue(probe.LastImage!.IsDisposed);
            Assert.IsNotNull(image.Preview?.Thumbnail);
            Assert.AreEqual(0, ((IReadOnlyList<string>)loop.Output[4].RuntimeValue!).Count);
        }
        finally
        {
            graph.IsRunning = false;
            probe.LastImage?.Dispose();
        }
    }

    [TestMethod]
    public void GetIterationOwners_UnconnectedCollectorOrMergedContinuation_RejectsBeforeExecution()
    {
        using var graph = ScenarioGraphEditing.Create();
        var collector = Add(graph, ScenarioMethodType.Collect);
        Assert.IsNull(graph.GetIterationOwners());
        Assert.IsFalse(graph.VerifyGraph());
        StringAssert.Contains(JsonSerializer.Serialize(ScenarioGraphEditing.Validate(graph)), "invalid_iteration_scope");
        var loop = AddLoop(graph, ["a"]);
        Connect(graph, loop.Output[1], collector.Input[1]);
        Assert.AreSame(loop, graph.GetIterationOwners()![collector]);
        Connect(graph, loop.Output[3], collector.Input[0]);
        Assert.IsNull(graph.GetIterationOwners());
        Assert.IsFalse(graph.VerifyGraph());
        Assert.IsFalse(ScenarioGraph.HasCycle(graph.Connections));
        Assert.IsTrue(ScenarioGraph.WouldCreateCycle(graph.Connections, loop.Output[4], loop.Input[1]));
    }

    [TestMethod]
    [DataRow(ScenarioMethodType.Break, 1)]
    [DataRow(ScenarioMethodType.Continue, 3)]
    public async Task Repeat_ControlTransfer_SkipsRemainingWorkAndCompletes(ScenarioMethodType control, int expected)
    {
        using var graph = ScenarioGraphEditing.Create();
        var repeat = Add(graph, ScenarioMethodType.Repeat);
        repeat.Input[1].InputObject.Value = 3;
        var split = Add(graph, ScenarioMethodType.OneToMany);
        var transfer = Add(graph, control);
        var fail = Add(graph, ScenarioMethodType.Throw);
        var done = Add(graph, ScenarioMethodType.Stop);
        Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], repeat.Input[0]);
        Connect(graph, repeat.Output[0], split.Input[0]);
        Connect(graph, split.Output[0], transfer.Input[0]);
        Connect(graph, split.Output[1], fail.Input[0]);
        Connect(graph, repeat.Output[2], done.Input[0]);
        var executed = await graph.ExecutePhaseAsync(graph.Nodes[0], new(), default);
        Assert.IsTrue(executed.Contains(done));
        Assert.AreEqual(expected, repeat.Output[3].RuntimeValue);
        Assert.AreEqual(NodeStatus.Unverified, fail.Status);
    }

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(1, true)]
    public async Task Try_RetriesOnlyFailures_ReportsAttemptAndRoutesResult(int retries, bool success)
    {
        using var graph = ScenarioGraphEditing.Create();
        var attempt = Add(graph, ScenarioMethodType.Try);
        attempt.Input[1].InputObject.Value = retries;
        attempt.Input[2].InputObject.Value = 0;
        var first = Add(graph, ScenarioMethodType.Equal);
        first.Input[2].InputObject.IsSelf = true;
        first.Input[2].InputObject.Value = 1;
        var branch = Add(graph, ScenarioMethodType.Condition);
        var fail = Add(graph, ScenarioMethodType.Throw);
        fail.Input[1].InputObject.Value = "expected";
        var ok = Add(graph, ScenarioMethodType.Concat);
        var error = Add(graph, ScenarioMethodType.Concat);
        var afterHandler = Add(graph, ScenarioMethodType.Concat);
        var finish = Add(graph, ScenarioMethodType.Stop);
        Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], attempt.Input[0]);
        Connect(graph, attempt.Output[0], branch.Input[0]);
        Connect(graph, attempt.Output[1], first.Input[1]);
        Connect(graph, first.Output[0], branch.Input[1]);
        Connect(graph, branch.Output[0], fail.Input[0]);
        Connect(graph, attempt.Output[2], ok.Input[0]);
        Connect(graph, attempt.Output[3], error.Input[0]);
        Connect(graph, (success ? ok : error).Output[0], afterHandler.Input[0]);
        Connect(graph, attempt.Output[7], finish.Input[0]);
        var executed = await graph.ExecutePhaseAsync(graph.Nodes[0], new(), default);
        Assert.IsTrue(executed.Contains(afterHandler));
        Assert.IsTrue(executed.Contains(finish));
        Assert.AreEqual(success, executed.Contains(ok));
        Assert.AreEqual(!success, executed.Contains(error));
        Assert.AreEqual(success ? "" : "expected", attempt.Output[4].RuntimeValue);
        Assert.AreEqual(retries + 1, attempt.Output[6].RuntimeValue);
    }

    [TestMethod]
    [DataRow(ScenarioMethodType.While)]
    [DataRow(ScenarioMethodType.WaitUntil)]
    public async Task Polling_RecomputesCondition_AndDoesNotScheduleItOutsideScope(ScenarioMethodType kind)
    {
        using var graph = ScenarioGraphEditing.Create();
        var probe = new Probe();
        using var services = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var check = new ScenarioMethod(typeof(Probe).GetMethod(nameof(Probe.Check))!, new PluginLocalInfo(),
            new ScenarioMethodAttribute("check"), ScenarioMethodType.PluginMethod, services).GenerateNode();
        graph.Nodes.Add(check);
        var poll = Add(graph, kind);
        var done = Add(graph, ScenarioMethodType.Stop);
        var wait = kind == ScenarioMethodType.WaitUntil;
        if (wait) poll.Input[3].InputObject.Value = 1;
        Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], poll.Input[0]);
        Connect(graph, check.Output[1], poll.Input[1]);
        Connect(graph, poll.Output[wait ? 0 : 2], done.Input[0]);
        var executed = await graph.ExecutePhaseAsync(graph.Nodes[0], new(), default);
        Assert.IsTrue(executed.Contains(done));
        Assert.IsFalse(executed.Contains(check));
        Assert.AreEqual(wait ? 1 : 3, probe.Calls);
        if (!wait) Assert.AreEqual(2, poll.Output[3].RuntimeValue);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task Repeat_NestedTryWaitsForExternalProducerBeforeEnteringBody(int loopBranch)
    {
        using var graph = ScenarioGraphEditing.Create();
        var split = Add(graph, ScenarioMethodType.OneToTwo);
        var loop = Add(graph, ScenarioMethodType.Repeat);
        var attempt = Add(graph, ScenarioMethodType.Try);
        var consumer = Add(graph, ScenarioMethodType.Concat);
        var producer = Add(graph, ScenarioMethodType.Concat);
        producer.Input[2].InputObject.Value = "ready";
        Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], split.Input[0]);
        Connect(graph, split.Output[loopBranch], loop.Input[0]);
        Connect(graph, split.Output[1 - loopBranch], producer.Input[0]);
        Connect(graph, loop.Output[0], attempt.Input[0]);
        Connect(graph, attempt.Output[0], consumer.Input[0]);
        Connect(graph, producer.Output[1], consumer.Input[2]);
        await graph.ExecutePhaseAsync(graph.Nodes[0], new(), default);
        Assert.AreEqual("ready", consumer.Output[1].RuntimeValue);
        Assert.AreEqual("", attempt.Output[4].RuntimeValue);
    }

    [TestMethod]
    public async Task Try_SiblingCanConsumeFinallyOutput_AfterSelectedHandlerFinishes()
    {
        using var graph = ScenarioGraphEditing.Create();
        var split = Add(graph, ScenarioMethodType.OneToTwo);
        var attempt = Add(graph, ScenarioMethodType.Try);
        var handler = Add(graph, ScenarioMethodType.Concat);
        var end = Add(graph, ScenarioMethodType.Concat);
        var cleanup = Add(graph, ScenarioMethodType.Concat);
        var consumer = Add(graph, ScenarioMethodType.Concat);
        handler.Input[2].InputObject.Value = "handled";
        cleanup.Input[3].InputObject.Value = "!";
        Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], split.Input[0]);
        Connect(graph, split.Output[0], attempt.Input[0]);
        Connect(graph, split.Output[1], consumer.Input[0]);
        Connect(graph, attempt.Output[2], handler.Input[0]);
        Connect(graph, handler.Output[0], end.Input[0]);
        Connect(graph, handler.Output[1], end.Input[2]);
        Connect(graph, attempt.Output[7], cleanup.Input[0]);
        Connect(graph, end.Output[1], cleanup.Input[2]);
        Connect(graph, cleanup.Output[1], consumer.Input[2]);
        await graph.ExecutePhaseAsync(graph.Nodes[0], new(), default);
        Assert.AreEqual("handled!", consumer.Output[1].RuntimeValue);
    }

    [TestMethod]
    public async Task Try_DataJoinConsumesHandlerAndFinallyWithoutFlowInput()
    {
        using var graph = ScenarioGraphEditing.Create();
        var attempt = Add(graph, ScenarioMethodType.Try);
        var handler = Add(graph, ScenarioMethodType.Concat);
        var cleanup = Add(graph, ScenarioMethodType.Concat);
        var join = Add(graph, ScenarioMethodType.Concat);
        handler.Input[2].InputObject.Value = "handled";
        cleanup.Input[2].InputObject.Value = "!";
        Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], attempt.Input[0]);
        Connect(graph, attempt.Output[2], handler.Input[0]);
        Connect(graph, attempt.Output[7], cleanup.Input[0]);
        Connect(graph, handler.Output[1], join.Input[2]);
        Connect(graph, cleanup.Output[1], join.Input[3]);
        await graph.ExecutePhaseAsync(graph.Nodes[0], new(), default);
        Assert.AreEqual("handled!", join.Output[1].RuntimeValue);
    }

    [TestMethod]
    public async Task ForEach_RetryBody_CapturesCurrentItemOnEveryAttempt()
    {
        using var graph = ScenarioGraphEditing.Create();
        var attempt = Add(graph, ScenarioMethodType.Try);
        attempt.Input[1].InputObject.Value = 1;
        attempt.Input[2].InputObject.Value = 0;
        var loop = AddLoop(graph, ["first", "last"]);
        var fail = Add(graph, ScenarioMethodType.Throw);
        Connect(graph, loop.Output[0], attempt.Input[0]);
        Connect(graph, attempt.Output[0], fail.Input[0]);
        Connect(graph, loop.Output[1], fail.Input[1]);
        await graph.ExecutePhaseAsync(graph.Nodes[0], new(), default);
        Assert.AreEqual("last", attempt.Output[4].RuntimeValue);
        Assert.AreEqual(2, attempt.Output[6].RuntimeValue);
    }

    [TestMethod]
    public async Task NestedReturn_StopsBothScopesAndReturnsTextOnce()
    {
        using var graph = ScenarioGraphEditing.Create();
        var repeat = Add(graph, ScenarioMethodType.Repeat);
        repeat.Input[1].InputObject.Value = 4;
        var attempt = Add(graph, ScenarioMethodType.Try);
        var result = Add(graph, ScenarioMethodType.Return);
        result.Input[1].InputObject.Value = "returned";
        var fail = Add(graph, ScenarioMethodType.Throw);
        Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], repeat.Input[0]);
        Connect(graph, repeat.Output[0], attempt.Input[0]);
        Connect(graph, attempt.Output[0], result.Input[0]);
        Connect(graph, repeat.Output[2], fail.Input[0]);
        var results = new List<string>();
        var executed = await graph.ExecutePhaseAsync(graph.Nodes[0], new ScenarioRunInputs { ReturnResult = results.Add }, default);
        Assert.IsTrue(executed.Contains(result));
        Assert.IsFalse(executed.Contains(fail));
        CollectionAssert.AreEqual(new[] { "returned" }, results);
    }

    [TestMethod]
    public async Task RegisteredChild_ReturnsPersistedTextAcrossRuns_AndDeleteClearsIt()
    {
        var previous = ServiceManager.Services;
        using var services = ScenarioPersistenceTests.CreateServices();
        ServiceManager.Services = services;
        using var child = ScenarioGraphEditing.Create();
        var directory = KitopiaPaths.GetScenarioDataDirectory(Guid.Parse(child.Uuid));
        try
        {
            var read = Add(child, ScenarioMethodType.ReadValue);
            var result = Add(child, ScenarioMethodType.Return);
            read.Input[1].InputObject.Value = "a/b";
            Connect(child, ((ScenarioMethodNode)child.Nodes[0]).Output[0], read.Input[0]);
            Connect(child, read.Output[0], result.Input[0]);
            Connect(child, read.Output[2], result.Input[1]);
            Assert.IsTrue(child.VerifyGraph(), child.InitError);
            var registry = services.GetRequiredService<IActionRegistry>();
            using var registration = registry.Register(child);
            var call = ScenarioMethod.CreateActionNode(child);
            var inputs = new ScenarioRunInputs { ScenarioId = child.Uuid };
            var write = new ScenarioMethod(ScenarioMethodType.StoreValue).GenerateNode();
            write.Input[1].InputObject.Value = "a/b";
            write.Input[2].InputObject.Value = "状态";
            Assert.IsTrue(await write.InvokeAsync(default, [], child.Values, child.TempValue, inputs));
            Assert.IsTrue(await call.InvokeAsync(default, [], child.Values, child.TempValue, inputs));
            Assert.AreEqual("状态", call.Output[1].RuntimeValue);
            Assert.AreEqual(true, read.Output[1].RuntimeValue);
            var remove = new ScenarioMethod(ScenarioMethodType.DeleteValue).GenerateNode();
            remove.Input[1].InputObject.Value = "a/b";
            Assert.IsTrue(await remove.InvokeAsync(default, [], child.Values, child.TempValue, inputs));
            Assert.IsTrue(await call.InvokeAsync(default, [], child.Values, child.TempValue, inputs));
            Assert.AreEqual("", call.Output[1].RuntimeValue);
            Assert.AreEqual(false, read.Output[1].RuntimeValue);
        }
        finally
        {
            ServiceManager.Services = previous;
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public async Task ListAt_PreservesNativeWindowHandles_AndRejectsScalarText()
    {
        using var graph = ScenarioGraphEditing.Create();
        var at = Add(graph, ScenarioMethodType.ListAt);
        var count = Add(graph, ScenarioMethodType.ListCount);
        var handles = new nint[] { 15, 42 };
        Assert.IsTrue(ScenarioGraph.CanAssign(typeof(IReadOnlyList<nint>), at.Input[1].InputObject.SerializeType));
        Assert.IsFalse(ScenarioGraph.CanAssign(typeof(string), at.Input[1].InputObject.SerializeType));
        at.Input[1].Receive(handles);
        count.Input[1].Receive(handles);
        at.Input[2].InputObject.Value = 1;
        Assert.IsTrue(await at.InvokeAsync(default, [], graph.Values, graph.TempValue, new()));
        Assert.IsTrue(await count.InvokeAsync(default, [], graph.Values, graph.TempValue, new()));
        Assert.AreEqual((nint)42, at.Output[1].RuntimeValue);
        Assert.AreEqual(2, count.Output[1].RuntimeValue);
    }

    [TestMethod]
    public async Task VariableSet_DynamicTextCannotCorruptStoredCounterOrPreventSaving()
    {
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IPluginManger, PluginMangerService>().BuildServiceProvider();
        ServiceManager.Services = services;
        try
        {
            using var graph = ScenarioGraphEditing.Create();
            graph.Values.Add("a", new CustomScenarioValue(typeof(BigInteger), BigInteger.One));
            var list = Add(graph, ScenarioMethodType.CreateList);
            list.Input[2].InputObject.Value = "not a number";
            var at = Add(graph, ScenarioMethodType.ListAt);
            var write = new ScenarioCatalog(null, graph).Create("VariableSet:a");
            graph.Nodes.Add(write);
            Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], list.Input[0]);
            Connect(graph, list.Output[1], at.Input[1]);
            Connect(graph, at.Output[1], write.Input[1]);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => graph.ExecutePhaseAsync(graph.Nodes[0], new(), default));
            Assert.AreEqual(NodeStatus.Error, write.Status);
            Assert.AreEqual(BigInteger.One, graph.Values["a"].Value);
            var json = JsonSerializer.Serialize(graph, ConfigManger.DefaultOptions);
            using var saved = JsonSerializer.Deserialize<Scenario>(json, ConfigManger.DefaultOptions)!;
            Assert.AreEqual(BigInteger.One, saved.Values["a"].Value);
        }
        finally { ServiceManager.Services = previous; }
    }

    [TestMethod]
    public async Task While_TwoCountersRoundTrip_BranchesOnZeroAndTransfersUnitsWithoutOverflow()
    {
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IPluginManger, PluginMangerService>().BuildServiceProvider();
        ServiceManager.Services = services;
        try
        {
            using var graph = ScenarioGraphEditing.Create();
            var catalog = new ScenarioCatalog(null, graph);
            var initial = BigInteger.One << 160;
            using var operations = JsonDocument.Parse($$"""
                [{"op":"add_variable","name":"a","type":"bigint","value":3},
                 {"op":"add_variable","name":"b","type":"bigint","value":"{{initial}}"}]
                """);
            ScenarioGraphEditing.Apply(graph, new(), operations.RootElement, catalog.Create);
            ScenarioMethodNode Variable(string id)
            {
                var node = catalog.Create(id);
                graph.Nodes.Add(node);
                return node;
            }
            var loop = Add(graph, ScenarioMethodType.While);
            loop.Input[2].InputObject.Value = -1;
            var always = Add(graph, ScenarioMethodType.IsZero);
            var readA = Variable("VariableGet:a");
            var zero = Add(graph, ScenarioMethodType.IsZero);
            var branch = Add(graph, ScenarioMethodType.Condition);
            var leave = Add(graph, ScenarioMethodType.Break);
            var dec = Add(graph, ScenarioMethodType.Decrement);
            var writeA = Variable("VariableSet:a");
            var readB = Variable("VariableGet:b");
            var inc = Add(graph, ScenarioMethodType.Increment);
            var writeB = Variable("VariableSet:b");
            Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], loop.Input[0]);
            Connect(graph, always.Output[1], loop.Input[1]);
            Connect(graph, loop.Output[0], readA.Input[0]);
            Connect(graph, readA.Output[1], zero.Input[1]);
            Connect(graph, zero.Output[1], branch.Input[1]);
            Connect(graph, branch.Output[0], leave.Input[0]);
            Connect(graph, branch.Output[1], dec.Input[0]);
            Connect(graph, readA.Output[1], dec.Input[1]);
            Connect(graph, dec.Output[1], writeA.Input[1]);
            Connect(graph, writeA.Output[0], readB.Input[0]);
            Connect(graph, readB.Output[1], inc.Input[1]);
            Connect(graph, inc.Output[1], writeB.Input[1]);
            var json = JsonSerializer.Serialize(graph, ConfigManger.DefaultOptions);
            using var loaded = JsonSerializer.Deserialize<Scenario>(json, ConfigManger.DefaultOptions)!;
            Assert.IsTrue(loaded.VerifyGraph(), loaded.InitError);
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await loaded.ExecutePhaseAsync(loaded.Nodes[0], new(), guard.Token);
            Assert.AreEqual(BigInteger.Zero, loaded.Values["a"].Value);
            Assert.AreEqual(initial + 3, loaded.Values["b"].Value);
            Assert.AreEqual(4, loaded.Nodes.OfType<ScenarioMethodNode>()
                .Single(n => n.ScenarioMethod is { Type: ScenarioMethodType.While }).Output[3].RuntimeValue);
        }
        finally { ServiceManager.Services = previous; }
    }

    [TestMethod]
    [DataRow(ScenarioMethodType.Repeat, 1_000_001, 1)]
    [DataRow(ScenarioMethodType.While, 1_000_001, 1)]
    [DataRow(ScenarioMethodType.While, 0, 0)]
    [DataRow(ScenarioMethodType.While, -1, 1)]
    public async Task Loop_LimitDoesNotRejectLargeBoundsOrReinterpretZero(ScenarioMethodType kind, int limit, int expected)
    {
        using var graph = ScenarioGraphEditing.Create();
        var loop = Add(graph, kind);
        loop.Input[^1].InputObject.Value = limit;
        if (kind == ScenarioMethodType.While)
            Connect(graph, Add(graph, ScenarioMethodType.IsZero).Output[1], loop.Input[1]);
        Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], loop.Input[0]);
        Connect(graph, loop.Output[0], Add(graph, ScenarioMethodType.Break).Input[0]);
        await graph.ExecutePhaseAsync(graph.Nodes[0], new(), default);
        Assert.AreEqual(expected, loop.Output[3].RuntimeValue);
    }

    [TestMethod]
    public async Task While_HostQuotaIsSharedWithTry_AndCannotBeCaughtOrResetByRetry()
    {
        var previous = ConfigManger.Configs;
        ConfigManger.Configs = new() { ["KitopiaConfig"] = new KitopiaConfig { scenarioIterationQuota = 3 } };
        try
        {
            using var graph = ScenarioGraphEditing.Create();
            var attempt = Add(graph, ScenarioMethodType.Try);
            attempt.Input[1].InputObject.Value = 101;
            attempt.Input[2].InputObject.Value = 0;
            var loop = Add(graph, ScenarioMethodType.While);
            loop.Input[2].InputObject.Value = -1;
            var inc = Add(graph, ScenarioMethodType.Increment);
            Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], attempt.Input[0]);
            Connect(graph, attempt.Output[0], loop.Input[0]);
            Connect(graph, Add(graph, ScenarioMethodType.IsZero).Output[1], loop.Input[1]);
            Connect(graph, loop.Output[1], inc.Input[1]);
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Assert.ThrowsExactlyAsync<Scenario.ScenarioLimitException>(
                () => graph.ExecutePhaseAsync(graph.Nodes[0], new(), guard.Token));
            Assert.AreEqual(1, attempt.Output[6].RuntimeValue);
            Assert.AreEqual(1, loop.Output[1].RuntimeValue);
            Assert.IsNull(loop.Output[3].RuntimeValue);
            ConfigManger.Config.scenarioIterationQuota = 4;
            loop.Input[2].InputObject.Value = 3;
            await graph.ExecutePhaseAsync(graph.Nodes[0], new(), guard.Token);
            Assert.AreEqual(3, loop.Output[3].RuntimeValue);
            Assert.AreEqual(new BigInteger(3), inc.Output[1].RuntimeValue);
        }
        finally { ConfigManger.Configs = previous; }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task While_CallerCancellationAndHostDeadline_AreDistinctFromCompletion(bool cancel)
    {
        var previous = ConfigManger.Configs;
        ConfigManger.Configs = new() { ["KitopiaConfig"] = new KitopiaConfig { scenarioPhaseTimeoutSeconds = 1 } };
        try
        {
            using var graph = ScenarioGraphEditing.Create();
            var loop = Add(graph, ScenarioMethodType.While);
            loop.Input[2].InputObject.Value = -1;
            Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], loop.Input[0]);
            Connect(graph, Add(graph, ScenarioMethodType.IsZero).Output[1], loop.Input[1]);
            var wait = Add(graph, ScenarioMethodType.WaitUntil);
            var never = Add(graph, ScenarioMethodType.IsZero);
            never.Input[1].InputObject.Value = BigInteger.One;
            Connect(graph, loop.Output[0], wait.Input[0]);
            Connect(graph, never.Output[1], wait.Input[1]);
            using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var run = graph.ExecutePhaseAsync(graph.Nodes[0], new(), caller.Token);
            if (cancel)
            {
                caller.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => run);
            }
            else await Assert.ThrowsExactlyAsync<Scenario.ScenarioLimitException>(() => run);
            Assert.IsNull(loop.Output[3].RuntimeValue);
        }
        finally { ConfigManger.Configs = previous; }
    }

    private static ScenarioMethodNode AddLoop(Scenario graph, string[] items)
    {
        var files = (ScenarioMethodNode)ScenarioMethodCategoryGroup.ForEditor(null, graph)
            .Childrens["lang.kitopia.scenarios.base_types"].Methods.Values.Single(node => node.Input[0].BindingName == "files").Copy();
        files.Input[0].InputObject.Value = items;
        graph.Nodes.Add(files);
        var loop = Add(graph, ScenarioMethodType.ForEach);
        Connect(graph, ((ScenarioMethodNode)graph.Nodes[0]).Output[0], loop.Input[0]);
        Connect(graph, files.Output[0], loop.Input[1]);
        return loop;
    }

    private static ScenarioMethodNode Add(Scenario graph, ScenarioMethodType type)
    {
        var template = ScenarioMethodCategoryGroup.ForEditor(null, graph).Childrens.Values
            .SelectMany(group => group.Methods.Values).Single(node => node.ScenarioMethod is { } method && method.Type == type);
        var node = (ScenarioMethodNode)template.Copy();
        graph.Nodes.Add(node);
        return node;
    }

    private static ScenarioMethodNode AddMap(Scenario graph, ScenarioMethodNode loop, IServiceProvider services)
    {
        var map = new ScenarioMethod(typeof(Probe).GetMethod(nameof(Probe.Map))!, new PluginLocalInfo(),
            new ScenarioMethodAttribute("map"), ScenarioMethodType.PluginMethod, services).GenerateNode();
        graph.Nodes.Add(map);
        Connect(graph, loop.Output[0], map.Input[0]);
        Connect(graph, loop.Output[1], map.Input[1]);
        Connect(graph, loop.Output[2], map.Input[2]);
        return map;
    }

    private static void Connect(Scenario graph, ConnectorItem source, ConnectorItem target)
    {
        Assert.IsTrue(ScenarioGraph.CanConnect(source, target));
        graph.Connections.Add(new ConnectionItem { Source = source, Target = target });
    }

    private sealed class Probe
    {
        public int Calls { get; private set; }
        public int Completions { get; private set; }
        public string[]? Results { get; private set; }
        public Action? Interrupt { get; init; }

        public async Task<string> Map(string path, int index, CancellationToken token)
        {
            await Task.Yield();
            Assert.AreEqual(Calls, index);
            Calls++;
            if (index == 1) Interrupt?.Invoke();
            token.ThrowIfCancellationRequested();
            return $"{index}/{path}";
        }

        public OpenCvSharp.Mat? LastImage { get; private set; }

        public ScreenCaptureResult Image()
        {
            if (LastImage != null) Assert.IsTrue(LastImage.IsDisposed);
            Calls++;
            LastImage = new OpenCvSharp.Mat(4, 4, OpenCvSharp.MatType.CV_8UC4, OpenCvSharp.Scalar.White);
            return new ScreenCaptureResult { Source = LastImage };
        }

        public bool Check() => ++Calls <= 2;

        public string Read()
        {
            Calls++;
            return "shared";
        }

        public void Done(IReadOnlyList<string> results)
        {
            Completions++;
            Results = results.ToArray();
        }
    }
}
