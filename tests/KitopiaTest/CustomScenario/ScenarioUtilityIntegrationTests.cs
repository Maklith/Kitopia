using System.Reflection;
using System.Text.Json;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.Services.Plugin;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using SharpHook.Testing;
using SharpHook.Data;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioUtilityIntegrationTests
{
    [TestMethod]
    public async Task McpSteps_CalculateAndParseCoordinates_RunThroughMouseMove()
    {
        using var hook = new TestGlobalHook();
        using var services = new ServiceCollection().AddSingleton(new MouseNodes(hook)).AddSingleton<MathNodes>()
            .AddSingleton<LogicNodes>().AddSingleton<TextNodes>().BuildServiceProvider();
        var plugin = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } };
        var group = new ScenarioMethodCategoryGroup { Name = "coordinate-conversions" };
        foreach (var type in new[] { typeof(MathNodes), typeof(LogicNodes), typeof(TextNodes), typeof(MouseNodes), typeof(InteractionNodes) })
        foreach (var method in type.GetMethods())
        {
            if (method.GetCustomAttribute<ScenarioMethodAttribute>() is not { Id: { } id } attr) continue;
            group.Methods.Add(id, new ScenarioMethod(method, plugin, attr, ScenarioMethodType.PluginMethod, services).GenerateNode());
        }
        var root = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
        var draft = new ScenarioDraft(null);
        root.Childrens.Add(group.Name, group);
        try
        {
            var steps = JsonSerializer.Deserialize<ScenarioStep[]>("""
                [{"id":"half","use":"math.calculate","args":{"left":21,"right":2,"operation":"/"}},
                 {"id":"center","use":"math.calculate","args":{"left":100,"right":"$half"}},
                 {"id":"x","use":"math.to-integer","args":{"value":"$center"}},
                 {"id":"text","use":"text.concat","args":{"left":"-20"}},
                 {"id":"y","use":"math.parse-integer","args":{"text":"$text"}},
                 {"id":"move","use":"mouse.move","args":{"x":"$x","y":"$y"}},
                 {"id":"label","use":"math.format-integer","args":{"value":"$x","format":"D4"}}]
                """, JsonSerializerOptions.Web)!;
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
            draft.Apply(JsonSerializer.SerializeToElement(ScenarioStep.Expand("coords", null, steps, null), json), null, null, default);
            Assert.IsEmpty(ScenarioGraphEditing.Validate(draft.Graph));
            await draft.Graph.ExecutePhaseAsync(draft.Graph.Nodes[0], new(), default);
            Assert.AreEqual("0111", ((ScenarioMethodNode)draft.Nodes["label"]).Output
                .Single(port => port.InputObject.SerializeType == typeof(string)).RuntimeValue);
            var change = hook.SimulatedEvents.Single().Mouse;
            Assert.AreEqual((short)111, change.X);
            Assert.AreEqual((short)-20, change.Y);
            steps[3] = JsonSerializer.Deserialize<ScenarioStep>("""{"id":"text","use":"interaction.prompt"}""", JsonSerializerOptions.Web)!;
            var prompt = new ScenarioDraft(null);
            prompt.Apply(JsonSerializer.SerializeToElement(ScenarioStep.Expand("prompt", null, steps, null), json), null, null, default);
            Assert.IsEmpty(ScenarioGraphEditing.Validate(graph: prompt.Graph));
            prompt.Graph.Dispose();
        }
        finally
        {
            draft.Graph.Dispose();
            root.Childrens.Remove(group.Name);
        }
    }

    [TestMethod]
    public async Task ChordAndDrag_ReleaseInReverseAndOnCancellation()
    {
        using var hook = new TestGlobalHook();
        new KeyboardSimulation(hook).Chord("Ctrl+Shift+S");
        CollectionAssert.AreEqual(new[] { KeyCode.VcLeftControl, KeyCode.VcLeftShift, KeyCode.VcS,
            KeyCode.VcS, KeyCode.VcLeftShift, KeyCode.VcLeftControl }, hook.SimulatedEvents.Select(e => e.Keyboard.KeyCode).ToArray());
        using var stop = new CancellationTokenSource();
        var drag = new MouseNodes(hook).Drag(1, 2, 10, 20, 3000, ct: stop.Token);
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => drag);
        CollectionAssert.AreEqual(new[] { EventType.MousePressed, EventType.MouseReleased },
            hook.SimulatedEvents.Where(e => e.Type is EventType.MousePressed or EventType.MouseReleased)
                .Select(e => e.Type).ToArray());
    }

    [TestMethod]
    public void Integers_BoundariesAndMalformedInput_NeverSilentlyWrap()
    {
        var math = new MathNodes();
        Assert.AreEqual(-3, math.ToInteger(-2.5));
        Assert.AreEqual(int.MinValue, math.ParseInteger(" -2147483648 "));
        Assert.ThrowsExactly<FormatException>(() => math.ParseInteger("1.1"));
        Assert.ThrowsExactly<OverflowException>(() => math.ParseInteger("2147483648"));
        foreach (var value in new[] { double.NaN, double.PositiveInfinity, int.MaxValue + .5, int.MinValue - .5 })
            Assert.ThrowsExactly<OverflowException>(() => math.ToInteger(value));
    }

    [TestMethod]
    public void JsonAndRegex_NestedListsAndRepeatedCaptures_PreserveOrder()
    {
        var json = new JsonNodes();
        var items = json.ParseArray(json.PathValue("""{"items":[{"id":42},"A12",null]}""", "$.items"));
        Assert.AreEqual("42", json.PathValue(items[0], "$.id"));
        Assert.AreEqual("missing", json.PathValue(items[0], "$.name", "missing"));
        Assert.AreEqual("null", items[2]);
        CollectionAssert.AreEqual(new[] { "1", "2" }, new RegexNodes().Captures(items[1], @"(?<digit>\d)+", "digit").ToArray());
        Assert.ThrowsExactly<JsonException>(() => json.ParseArray("{}"));
    }

    [TestMethod]
    public async Task Command_NonZeroExitAndTimeout_KeepStreamsSeparateAndStopWaiting()
    {
        var nodes = new SystemNodes();
        var windows = OperatingSystem.IsWindows();
        var result = await nodes.Command(windows ? "echo out & echo err 1>&2 & exit /b 7" : "echo out; echo err >&2; exit 7");
        Assert.AreEqual(7, result.ExitCode);
        Assert.AreEqual("out", result.Stdout.Trim());
        Assert.AreEqual("err", result.Stderr.Trim());
        Assert.AreEqual("fallback", nodes.ReadEnvironment(Guid.NewGuid().ToString("N"), "fallback"));
        await Assert.ThrowsAsync<OperationCanceledException>(() => nodes.Command("echo test", ct: new CancellationToken(true)));
        await Assert.ThrowsAsync<TimeoutException>(() => nodes.Command(windows ? "Start-Sleep -Seconds 10" : "sleep 10",
            windows ? "powershell" : "sh", timeout: 200).WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
