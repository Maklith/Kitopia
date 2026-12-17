using System.Text.Json;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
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
            var restored = loaded.Nodes.OfType<ScenarioMethodNode>().Single(node => node.ScenarioMethod.Type == ScenarioMethodType.ForEach);
            Assert.IsTrue(loaded.VerifyGraph());
            await loaded.ExecutePhaseAsync(loaded.Nodes[0], new(), CancellationToken.None);
            CollectionAssert.AreEqual(new[] { "a.txt", "a.txt" }, ((IReadOnlyList<string>)restored.Output[4].RuntimeValue!).ToArray());
        }
        finally
        {
            ServiceManager.Services = previous;
        }
    }

    [DataTestMethod]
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

    [DataTestMethod]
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
        var template = ScenarioMethodCategoryGroup.ForEditor(null, graph).Childrens["lang.kitopia.scenarios.node_controls"]
            .Methods.Values.Single(node => node.ScenarioMethod.Type == type);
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
