using System.Numerics;
using System.Text.Json;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using PluginCore.CustomScenario.Attribute.Scenario;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;
using static Kitopia.Desktop.Features.CustomScenario.ScenarioMethodType;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioProgrammingTests : IDisposable
{
    private readonly Scenario _graph = ScenarioGraphEditing.Create();
    private ScenarioMethodNode Start => (ScenarioMethodNode)_graph.Nodes[0];

    public void Dispose() => _graph.Dispose();

    private ScenarioMethodNode Add(ScenarioMethodType type)
    {
        var node = new ScenarioCatalog(null, _graph).Create("builtin:" + type);
        _graph.Nodes.Add(node);
        return node;
    }

    private void Wire(ScenarioMethodNode from, int output, ScenarioMethodNode to, int input)
    {
        Assert.IsTrue(TaskEditorViewModel.TryConnect(
            _graph, from.Output[output], to.Input[input], null));
    }

    private Task Run(CancellationToken token = default) => _graph.ExecutePhaseAsync(Start, new(), token);

    [TestMethod]
    public async Task Expression_ReinfersOnEdit_AndRejectsIncompatibleConnections()
    {
        var calc = Add(Expression);
        var branch = Add(Condition);
        Wire(Start, 0, calc, 0);
        Assert.AreEqual(typeof(double), calc.Output[1].EffectiveType);
        Assert.IsFalse(ScenarioGraph.CanConnect(calc.Output[1], branch.Input[1]));
        calc.Input[1].InputObject.Value = "sqrt(x) >= y && y != 0";
        calc.Input[2].InputObject.Value = 9d;
        calc.Input[3].InputObject.Value = 3d;
        Assert.AreEqual(typeof(bool), calc.Output[1].EffectiveType);
        Wire(calc, 1, branch, 1);
        await Run();
        Assert.AreEqual(true, calc.Output[1].RuntimeValue);
        calc.Input[1].InputObject.Value = "x - y";
        Assert.IsFalse(_graph.VerifyGraph());
        Assert.IsNotEmpty(ScenarioGraphEditing.Validate(_graph));
        calc.Input[1].InputObject.Value = "x.unknown()";
        Assert.IsFalse(calc.InputDataIsEnough(_graph.Connections));
    }

    [TestMethod]
    public void SplitExpressionWire_TracksTypeChangesInEditorAndMcpValidation()
    {
        var editor = new TaskEditorViewModel();
        editor.Scenario.Dispose();
        editor.Scenario = _graph;
        try
        {
            var formula = Add(Expression);
            formula.Input[1].InputObject.Value = "x > y";
            Wire(Start, 0, formula, 0);
            Wire(formula, 1, Add(Condition), 1);
            editor.SplitConnection(_graph.Connections.Last(), default);
            var knot = _graph.Nodes.OfType<KnotNodeViewModel>().Single();
            Assert.IsNotNull(knot.Connector);
            Assert.AreEqual(typeof(bool), knot.Connector.EffectiveType);
            Assert.IsTrue(_graph.VerifyGraph(), _graph.InitError);
            formula.Input[1].InputObject.Value = "x + y";
            Assert.AreEqual(typeof(double), knot.Connector.EffectiveType);
            Assert.IsFalse(_graph.VerifyGraph());
            StringAssert.Contains(JsonSerializer.Serialize(ScenarioGraphEditing.Validate(_graph)), "incompatible_connection");
        }
        finally { CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.UnregisterAll(editor); }
    }

    [TestMethod]
    public async Task ExactMathAndComparison_DoNotRoundToDouble()
    {
        var value = BigInteger.One << 200;
        var math = Add(IntegerMath);
        math.Input[1].InputObject.Value = value;
        math.Input[3].InputObject.Value = BigInteger.One;
        var compare = Add(IntegerCompare);
        compare.Input[2].InputObject.Value = ">";
        compare.Input[3].InputObject.Value = value;
        Wire(Start, 0, math, 0);
        Wire(math, 1, compare, 1);
        await Run();
        Assert.AreEqual(value + 1, math.Output[1].RuntimeValue);
        Assert.AreEqual(true, compare.Output[1].RuntimeValue);
    }

    [TestMethod]
    public async Task RecursiveFactorial_RoundTripsAndEachCallHasItsOwnLocals()
    {
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IPluginManger, PluginMangerService>().BuildServiceProvider();
        ServiceManager.Services = services;
        try
        {
            _graph.TempValue.Add("n", new CustomScenarioValue(typeof(object), "untouched"));
            var catalog = new ScenarioCatalog(null, _graph);
            var set = catalog.Create("TempVariableSet:n");
            var get = catalog.Create("TempVariableGet:n");
            _graph.Nodes.Add(set);
            _graph.Nodes.Add(get);
            var f = Add(Function);
            var zero = Add(IsZero);
            var branch = Add(Condition);
            var one = Add(Increment);
            var done = Add(FunctionReturn);
            var dec = Add(Decrement);
            var recurse = Add(Call);
            var product = Add(IntegerMath);
            product.Input[2].InputObject.Value = "*";
            var result = Add(FunctionReturn);
            Wire(f, 0, set, 0);
            Wire(f, 1, set, 1);
            Wire(set, 0, zero, 0);
            Wire(f, 1, zero, 1);
            Wire(zero, 1, branch, 1);
            Wire(branch, 0, one, 0);
            Wire(one, 1, done, 1);
            Wire(branch, 1, dec, 0);
            Wire(f, 1, dec, 1);
            Wire(dec, 1, recurse, 2);
            Wire(recurse, 0, get, 0);
            Wire(get, 1, product, 1);
            Wire(recurse, 1, product, 3);
            Wire(product, 1, result, 1);
            var n = Add(Increment);
            n.Input[1].InputObject.Value = new BigInteger(24);
            var call = Add(Call);
            Wire(Start, 0, n, 0);
            Wire(n, 1, call, 2);
            await Run();
            Assert.AreEqual(BigInteger.Parse("15511210043330985984000000"), call.Output[1].RuntimeValue);
            Assert.AreEqual("untouched", _graph.TempValue["n"].Value);
            var json = JsonSerializer.Serialize(_graph, ConfigManger.DefaultOptions);
            using var loaded = JsonSerializer.Deserialize<Scenario>(json, ConfigManger.DefaultOptions)!;
            Assert.IsTrue(loaded.VerifyGraph(), loaded.InitError);
            await loaded.ExecutePhaseAsync(loaded.Nodes[0], new(), default);
            Assert.AreEqual(call.Output[1].RuntimeValue, ((ScenarioMethodNode)loaded.Nodes.Last()).Output[1].RuntimeValue);
        }
        finally { ServiceManager.Services = previous; }
    }

    [TestMethod]
    public async Task GenericLists_RetainNativeTypeAndOrder_ThroughMapAndDistinct()
    {
        var f = Add(Function);
        var inc = Add(Increment);
        Wire(f, 1, inc, 1);
        Wire(inc, 1, Add(FunctionReturn), 1);
        var a = Add(Increment);
        var b = Add(Increment);
        b.Input[1].InputObject.Value = new BigInteger(9);
        var first = Add(ListAppend);
        var second = Add(ListAppend);
        var merge = Add(ListMerge);
        var unique = Add(ListDistinct);
        var contains = Add(ListContains);
        var at = Add(ListAt);
        var map = Add(Map);
        Wire(Start, 0, a, 0);
        Wire(a, 1, first, 2);
        Wire(first, 1, second, 1);
        Wire(b, 1, second, 2);
        Wire(second, 1, merge, 1);
        Wire(first, 1, merge, 2);
        Wire(merge, 1, unique, 1);
        Wire(unique, 1, at, 1);
        Wire(unique, 1, contains, 1);
        Wire(b, 1, contains, 2);
        Wire(unique, 1, map, 2);
        Assert.AreEqual(typeof(BigInteger[]), unique.Output[1].EffectiveType);
        Assert.AreEqual(typeof(BigInteger), at.Output[1].EffectiveType);
        await Run();
        CollectionAssert.AreEqual(new BigInteger[] { 1, 10, 1 }, (BigInteger[])merge.Output[1].RuntimeValue!);
        CollectionAssert.AreEqual(new BigInteger[] { 2, 11 }, (BigInteger[])map.Output[1].RuntimeValue!);
        Assert.AreEqual(BigInteger.One, at.Output[1].RuntimeValue);
        Assert.AreEqual(true, contains.Output[1].RuntimeValue);
        CollectionAssert.AreEqual(new object[] { "a", 3 }, ScenarioData.ToArray(["a", 3]));
    }

    [TestMethod]
    public async Task Record_ProjectsAndChecksFields_AndInfersConstantKey()
    {
        var value = Add(Increment);
        var pair = Add(DictionaryPair);
        var record = Add(Record);
        var get = Add(DictionaryGet);
        Wire(Start, 0, value, 0);
        Wire(value, 1, pair, 2);
        Wire(pair, 1, record, 1);
        Wire(record, 1, get, 1);
        record.Input[2].InputObject.Value = "name:bigint";
        Assert.AreEqual(typeof(BigInteger), get.Output[1].EffectiveType);
        await Run();
        Assert.AreEqual(BigInteger.One, get.Output[1].RuntimeValue);
        Assert.AreEqual(true, get.Output[2].RuntimeValue);
        get.Input[2].InputObject.Value = "missing";
        Assert.AreEqual(typeof(object), get.Output[1].EffectiveType);
        await Run();
        Assert.AreEqual(false, get.Output[2].RuntimeValue);
        Assert.IsNull(get.Output[1].RuntimeValue);
        record.Input[2].InputObject.Value = "id:int,id:int";
        Assert.IsFalse(record.InputDataIsEnough(_graph.Connections));
        Assert.IsNotEmpty(ScenarioGraphEditing.Validate(_graph));
        var fields = JsonSerializer.Deserialize<Dictionary<string, object?>>("{\"n\":2,\"tags\":[true],\"user\":{},\"extra\":1}")!;
        var projected = ScenarioData.Record(fields, "n:double,tags:list,user:record");
        Assert.AreEqual(2d, projected["n"]);
        Assert.IsFalse(projected.ContainsKey("extra"));
        Assert.ThrowsExactly<InvalidOperationException>(() => ScenarioData.Record(fields, "n:bool"));
        Assert.ThrowsExactly<InvalidOperationException>(() => ScenarioData.Record(fields, "x:int"));
    }

    [TestMethod]
    public void Images_AreTrackedInNestedAndCyclicContainers()
    {
        using var image = new OpenCvSharp.Mat();
        var map = new Dictionary<string, object?>();
        map["items"] = new object[] { map, new ScreenCaptureResult { Source = image } };
        Assert.AreSame(image, ScenarioData.Images(map).Single());
    }

    [TestMethod]
    public async Task Function_InvalidBoundariesAndUnknownNamesAreRejected()
    {
        var call = Add(Call);
        Wire(Start, 0, call, 0);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Run());
        var f = Add(Function);
        Wire(f, 1, call, 2);
        Assert.IsNull(_graph.Functions());
    }

    [TestMethod]
    public async Task ParallelBreakpoints_ExposeBothLocalFramesOnOriginalCanvasNode()
    {
        _graph.TempValue.Add("local", new CustomScenarioValue(typeof(object), "caller"));
        var set = new ScenarioCatalog(null, _graph).Create("TempVariableSet:local");
        _graph.Nodes.Add(set);
        var f = Add(Function);
        var ret = Add(FunctionReturn);
        ret.HasBreakpoint = true;
        Wire(f, 1, set, 1);
        Wire(set, 0, ret, 0);
        Wire(f, 1, ret, 1);
        var pair = Add(ParallelCall);
        pair.Input[3].InputObject.Value = "f";
        var a = Add(Increment);
        var b = Add(Increment);
        b.Input[1].InputObject.Value = BigInteger.One;
        Wire(Start, 0, pair, 0);
        Wire(a, 1, pair, 2);
        Wire(b, 1, pair, 4);
        var session = new ScenarioDebugger();
        var stops = System.Threading.Channels.Channel.CreateUnbounded<ScenarioNodeBase>();
        session.Paused += node => stops.Writer.TryWrite(node);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _graph.Debugger = session;
        var run = Run(timeout.Token);
        try
        {
            List<string> locals = [];
            for (var i = 0; i < 2; i++)
            {
                Assert.AreSame(ret, await stops.Reader.ReadAsync(timeout.Token));
                var watch = session.Watch(false)!;
                var local = watch.Groups.SelectMany(group => group.Values).Single(v => v.Name == "local");
                locals.Add("local = " + local.Preview.Summary);
                Assert.AreEqual("null → " + local.Preview.Summary, local.Change);
                Assert.IsFalse(session.Watch(true, 1)!.Groups.SelectMany(g => g.Values).Any(v => v.Name == "local" && v.Changed));
                Assert.AreEqual(local.Preview.Summary, watch.Port(ret.Input[1]).Preview.Summary);
                Assert.AreSame(pair, session.Watch(true, 1)!.CanvasNode);
                Assert.AreEqual("caller", session.Watch(true, 1)!.Groups.SelectMany(g => g.Values).Single(v => v.Name == "local").Preview.Summary);
                Assert.AreEqual(2, session.Frames().Count());
                session.Resume(ScenarioDebugAction.Continue);
            }
            await run;
            CollectionAssert.AreEquivalent(new[] { "local = 1", "local = 2" }, locals);
            Assert.AreEqual("caller", _graph.TempValue["local"].Value);
        }
        finally
        {
            timeout.Cancel();
            _graph.Debugger = null;
        }
    }

    [TestMethod]
    public async Task LoopDebug_ReportsIterationAndBranchWithoutReusingPreviousResult()
    {
        var loop = Add(Repeat);
        loop.Input[1].InputObject.Value = 2;
        var calc = Add(Expression);
        calc.Input[1].InputObject.Value = "x == 0";
        var branch = Add(Condition);
        Wire(Start, 0, loop, 0);
        Wire(loop, 0, calc, 0);
        Wire(loop, 1, calc, 2);
        Wire(calc, 0, branch, 0);
        Wire(calc, 1, branch, 1);
        calc.HasBreakpoint = branch.HasBreakpoint = true;
        var session = new ScenarioDebugger();
        var stops = System.Threading.Channels.Channel.CreateUnbounded<ScenarioNodeBase>();
        session.Paused += n => stops.Writer.TryWrite(n);
        _graph.Debugger = session;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = Run(timeout.Token);
        try
        {
            for (var iteration = 0; iteration < 2; iteration++)
            {
                Assert.AreSame(calc, await stops.Reader.ReadAsync(timeout.Token));
                var before = session.Watch(false)!;
                StringAssert.Contains(before.Iteration!, (iteration + 1).ToString());
                StringAssert.Contains(before.Visit, (iteration + 1).ToString());
                Assert.AreEqual(iteration.ToString(), before.Port(loop.Output[1]).Preview.Summary);
                Assert.AreEqual(Kitopia.Feature.Localization.Lang.Get("lang.kitopia.editor.debug_pending"), before.Port(calc.Output[1]).Preview.Summary);
                session.Resume(ScenarioDebugAction.Continue);
                Assert.AreSame(branch, await stops.Reader.ReadAsync(timeout.Token));
                var prior = session.Watch(false)!.Groups[0].Values.Single();
                Assert.AreEqual((iteration == 0).ToString(), prior.Preview.Summary);
                Assert.AreEqual(iteration == 0 ? null : "True → False", prior.Change);
                session.Resume(ScenarioDebugAction.InspectResult);
                Assert.AreSame(branch, await stops.Reader.ReadAsync(timeout.Token));
                var result = session.Watch(false)!;
                Assert.AreEqual(prior.Change, result.Groups[0].Values.Single().Change);
                Assert.AreEqual(Kitopia.Feature.Localization.Lang.Get("lang.kitopia.editor.debug_taken"), result.Port(branch.Output[iteration]).Preview.Summary);
                Assert.AreEqual(Kitopia.Feature.Localization.Lang.Get("lang.kitopia.editor.debug_skipped"), result.Port(branch.Output[1 - iteration]).Preview.Summary);
                session.Resume(ScenarioDebugAction.Continue);
            }
            await run;
        }
        finally
        {
            timeout.Cancel();
            _graph.Debugger = null;
        }
    }

    [TestMethod]
    public async Task FunctionDebug_HidesPasswordPassedFromCallerEvenOnReveal()
    {
        var source = new ScenarioMethod(VariableGet) { ValueName = "secret", ValueDataType = typeof(string) }.GenerateNode();
        _graph.Values.Add("secret", new CustomScenarioValue(typeof(string), "never-display"));
        _graph.Nodes.Add(source);
        source.Output[1].HidePreview = true;
        var call = Add(Call);
        Wire(Start, 0, call, 0);
        Wire(source, 1, call, 2);
        var function = Add(Function);
        var ret = Add(FunctionReturn);
        Wire(function, 1, ret, 1);
        ret.HasBreakpoint = true;
        var session = new ScenarioDebugger();
        var watch = new TaskCompletionSource<ScenarioInspection>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Paused += _ =>
        {
            watch.SetResult(session.Watch(true)!);
            session.Resume(ScenarioDebugAction.Continue);
        };
        _graph.Debugger = session;
        try
        {
            await Run();
            Assert.IsTrue(watch.Task.IsCompletedSuccessfully);
            var inspection = await watch.Task;
            foreach (var value in inspection.Groups.SelectMany(g => g.Values))
                Assert.DoesNotContain("never-display", value.Preview.ToString());
            Assert.AreEqual("••••", inspection.Groups.SelectMany(g => g.Values).First(v => v.Name == Kitopia.Feature.Localization.Lang.Get(ret.Input[1].Title!)).Preview.Summary);
            Assert.AreEqual("never-display", call.Output[1].RuntimeValue);
        }
        finally { _graph.Debugger = null; }
    }

    private sealed class ImagesProbe(OpenCvSharp.Mat created, CancellationTokenSource? cancel)
    {
        public Dictionary<string, object?> Produce(ScreenCaptureResult borrowed)
        {
            cancel?.Cancel();
            return new() { ["items"] = new[] { borrowed, new ScreenCaptureResult { Source = created } } };
        }
    }

    [TestMethod]
    [DataRow("success")]
    [DataRow("invalidReturn")]
    [DataRow("cancel")]
    public async Task PluginImageContainer_ReleasesOnlyNewImagesWhenFrameExits(string exit)
    {
        using var borrowed = new OpenCvSharp.Mat();
        using var created = new OpenCvSharp.Mat();
        using var cts = new CancellationTokenSource();
        using var services = new ServiceCollection().AddSingleton(new ImagesProbe(created, exit == "cancel" ? cts : null))
            .BuildServiceProvider();
        var produce = new ScenarioMethod(typeof(ImagesProbe).GetMethod(nameof(ImagesProbe.Produce))!, new PluginLocalInfo(),
            new ScenarioMethodAttribute("produce"), PluginMethod, services).GenerateNode();
        _graph.Nodes.Add(produce);
        _graph.Values.Add("source", new CustomScenarioValue(typeof(ScreenCaptureResult), new ScreenCaptureResult { Source = borrowed }));
        var source = new ScenarioMethod(VariableGet) { ValueDataType = typeof(ScreenCaptureResult), ValueName = "source" }.GenerateNode();
        _graph.Nodes.Add(source);
        var call = Add(Call);
        Wire(Start, 0, source, 0);
        Wire(source, 1, call, 2);
        var f = Add(Function);
        Wire(f, 1, produce, 1);
        var ret = Add(FunctionReturn);
        Wire(produce, 0, ret, 0);
        Wire(exit == "invalidReturn" ? produce : Add(Increment), 1, ret, 1);
        if (exit == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() => Run(cts.Token));
        else if (exit == "invalidReturn") await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Run(cts.Token));
        else await Run(cts.Token);
        Assert.IsFalse(borrowed.IsDisposed);
        Assert.IsTrue(created.IsDisposed);
    }

    private sealed class Rendezvous(bool fail)
    {
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool FirstExited { get; private set; }

        public async Task<BigInteger> Meet(BigInteger argument, CancellationToken token)
        {
            if (argument == 1)
            {
                _first.SetResult();
                try { await _second.Task.WaitAsync(token); }
                finally { FirstExited = true; }
            }
            else
            {
                await _first.Task.WaitAsync(token);
                if (fail) throw new InvalidOperationException("branch failed");
                _second.SetResult();
            }
            return argument;
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ParallelCall_OverlapsCallsToSameFunction_JoinsInOrderAndCancelsSiblingOnFailure(bool fail)
    {
        var probe = new Rendezvous(fail);
        using var services = new ServiceCollection().AddSingleton(probe).BuildServiceProvider();
        var meet = new ScenarioMethod(typeof(Rendezvous).GetMethod(nameof(Rendezvous.Meet))!, new PluginLocalInfo(),
            new ScenarioMethodAttribute("meet"), PluginMethod, services).GenerateNode();
        _graph.Nodes.Add(meet);
        var f = Add(Function);
        Wire(f, 1, meet, 1);
        Wire(meet, 1, Add(FunctionReturn), 1);
        var parallel = Add(ParallelCall);
        parallel.Input[3].InputObject.Value = "f";
        var a = Add(Increment);
        var b = Add(Increment);
        b.Input[1].InputObject.Value = BigInteger.One;
        Wire(Start, 0, parallel, 0);
        Wire(a, 1, parallel, 2);
        Wire(b, 1, parallel, 4);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (fail)
        {
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Run(timeout.Token));
            Assert.AreEqual("branch failed", error.Message);
            Assert.IsNull(parallel.Output[1].RuntimeValue);
            Assert.IsNull(parallel.Output[2].RuntimeValue);
        }
        else
        {
            await Run(timeout.Token);
            Assert.AreEqual(BigInteger.One, parallel.Output[1].RuntimeValue);
            Assert.AreEqual(new BigInteger(2), parallel.Output[2].RuntimeValue);
        }
        Assert.IsTrue(probe.FirstExited);
        Assert.IsFalse(timeout.IsCancellationRequested);
    }

    [TestMethod]
    public async Task ParallelCall_SharesHostBudgetAndRejectsNestedFanout()
    {
        var previous = ConfigManger.Configs;
        ConfigManger.Configs = new() { ["KitopiaConfig"] = new KitopiaConfig { scenarioIterationQuota = 1 } };
        try
        {
            var f = Add(Function);
            Wire(f, 1, Add(FunctionReturn), 1);
            var parallel = Add(ParallelCall);
            parallel.Input[3].InputObject.Value = "f";
            Wire(Start, 0, parallel, 0);
            await Assert.ThrowsExactlyAsync<Scenario.ScenarioLimitException>(() => Run());
            ConfigManger.Config.scenarioIterationQuota = 2;
            await Run();
            ConfigManger.Config.scenarioIterationQuota = 10;
            var nested = Add(ParallelCall);
            nested.Input[3].InputObject.Value = "f";
            Wire(f, 0, nested, 0);
            await Assert.ThrowsExactlyAsync<Scenario.ScenarioLimitException>(() => Run());
        }
        finally { ConfigManger.Configs = previous; }
    }

    [TestMethod]
    public async Task Recursion_StopsAtHostDepthInsteadOfOverflowingStack()
    {
        var f = Add(Function);
        Wire(f, 0, Add(Call), 0);
        Wire(Start, 0, Add(Call), 0);
        await Assert.ThrowsExactlyAsync<Scenario.ScenarioLimitException>(() => Run());
    }
}
