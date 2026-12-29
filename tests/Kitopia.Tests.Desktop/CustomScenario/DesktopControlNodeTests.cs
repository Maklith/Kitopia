using System.Drawing;
using System.Reflection;
using System.Text.Json;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginHost = PluginCore.Kitopia;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class DesktopControlNodeTests
{
    private readonly FakeDesktopControl _desktop = new();
    private readonly DesktopControlNodes _nodes = new();
    private IServiceProvider? _original;
    private ServiceProvider _services = null!;

    [TestInitialize]
    public void Initialize()
    {
        _original = PluginHost.ServiceProvider;
        _services = new ServiceCollection().AddSingleton<IDesktopControl>(_desktop).AddSingleton(_nodes).BuildServiceProvider();
        PluginHost.ServiceProvider = _services;
    }

    [TestCleanup]
    public void Cleanup()
    {
        PluginHost.ServiceProvider = _original;
        _services.Dispose();
    }

    [TestMethod]
    public void ScenarioMethods_ExposeStableIdsAndLocalizedOutputs()
    {
        var type = typeof(DesktopControlNodes);
        var ids = new HashSet<string>();
        var keys = new HashSet<string> { type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name };
        foreach (var method in type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public))
        {
            var attribute = method.GetCustomAttribute<ScenarioMethodAttribute>();
            Assert.IsNotNull(attribute, method.Name);
            Assert.IsTrue(ids.Add(attribute.Id!), method.Name);
            keys.Add(attribute.Name);
            keys.Add(attribute.Name + ".description");
            var node = new ScenarioMethod(method, new PluginLocalInfo(), attribute, ScenarioMethodType.PluginMethod, _services).GenerateNode();
            if (attribute.Id!.StartsWith("window.") && attribute.Id != "window.foreground")
                Assert.AreEqual(typeof(nint), node.Input[1].InputObject.SerializeType);
            foreach (var port in node.Input.Skip(1).Concat(node.Output.Skip(1)))
            {
                Assert.IsNotNull(port.Title, method.Name);
                keys.Add(port.Title);
            }
        }

        CollectionAssert.AreEquivalent(new[] { "mouse.position", "window.foreground", "window.exists", "window.bounds",
            "window.move", "window.resize", "window.maximize", "window.minimize", "window.restore", "window.close",
            "audio.get-volume", "audio.set-volume", "audio.get-mute", "audio.set-mute", "system.lock", "screen.list",
            "screen.primary-size", "screen.at-mouse", "file.recycle" }, ids.ToArray());
        foreach (var culture in new[] { "zh-CN", "en-US" })
        {
            using var stream = type.Assembly.GetManifestResourceStream($"KitopiaEx.lang.{culture}.json");
            using var resources = JsonDocument.Parse(stream!);
            foreach (var key in keys)
                Assert.IsTrue(resources.RootElement.TryGetProperty(key, out var value) && !string.IsNullOrWhiteSpace(value.GetString()),
                    $"{culture}: {key}");
        }
    }

    [TestMethod]
    public async Task MouseAndWindowNodes_UnboxIntegerPortsDuringScenarioInvocation()
    {
        _desktop.Mouse = new Point(-10, 20);
        _desktop.Bounds = new Rect(-100, 30, 400, 300);
        foreach (var name in new[] { nameof(DesktopControlNodes.GetMousePosition), nameof(DesktopControlNodes.GetWindowBounds) })
        {
            var method = typeof(DesktopControlNodes).GetMethod(name)!;
            var node = new ScenarioMethod(method, new PluginLocalInfo(), method.GetCustomAttribute<ScenarioMethodAttribute>()!,
                ScenarioMethodType.PluginMethod, _services).GenerateNode();
            var window = name == nameof(DesktopControlNodes.GetWindowBounds);
            if (window) node.Input[1].InputObject.Value = _nodes.GetForegroundWindow();
            var values = new ObservableDictionary<string, CustomScenarioValue>();
            Assert.IsTrue(await node.InvokeAsync(CancellationToken.None, [], values, values, values));
            var outputs = node.Output.Skip(1).ToDictionary(c => c.AutoUnboxPropertyName, c => c.InputObject.Value);
            Assert.AreEqual(window ? 4 : 2, outputs.Count);
            Assert.AreEqual(window ? -100 : -10, outputs["X"]);
            Assert.AreEqual(window ? 30 : 20, outputs["Y"]);
            if (!window) continue;
            Assert.AreEqual(400, outputs["Width"]);
            Assert.AreEqual(300, outputs["Height"]);
        }
    }

    [TestMethod]
    public void ScreenNodes_UseVirtualBoundsAndExclusiveRightEdge()
    {
        _desktop.Screens = [new() { ScreenInfo = new Rect(-800, -100, 800, 600), HMonitor = 9 },
            new() { ScreenInfo = new Rect(0, 0, 1920, 1080), HMonitor = 10 }];
        Assert.AreEqual(new DesktopControlNodes.Dimensions(1920, 1080), _nodes.GetPrimaryScreenSize());
        _desktop.Mouse = new Point(-1, 0);
        Assert.AreEqual(new DesktopControlNodes.ScreenResult(0, _desktop.Screens[0], -800, -100, 800, 600), _nodes.GetMouseScreen());
        _desktop.Mouse = new Point(0, 0);
        Assert.AreEqual(1, _nodes.GetMouseScreen().Index);
        _desktop.Mouse = new Point(1920, 0);
        Assert.ThrowsExactly<InvalidOperationException>(() => _nodes.GetMouseScreen());
    }

    [TestMethod]
    public void Controls_RejectInvalidInputsBeforeDispatch()
    {
        Assert.IsFalse(_nodes.WindowExists(0));
        Assert.IsTrue(_nodes.WindowExists(42));
        Assert.ThrowsExactly<ArgumentException>(() => _nodes.CloseWindow(0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.ResizeWindow(42, 0, 100));
        Assert.ThrowsExactly<OperationCanceledException>(() => _nodes.LockWorkstation(new CancellationToken(true)));
        _nodes.SetMute(true);
        _nodes.SetVolume(100);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.SetVolume(-1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.SetVolume(101));
        Assert.AreEqual(100, _nodes.GetVolume());
        Assert.IsTrue(_nodes.GetMute());
    }

    [TestMethod]
    public void Nodes_WithoutPlatformService_ReportUnsupported()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        PluginHost.ServiceProvider = services;
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => _nodes.GetMousePosition());
    }

    [TestMethod]
    public async Task RecycleNode_PropagatesFailureWithoutRetry()
    {
        using var cancellation = new CancellationTokenSource();
        const string path = @"C:\not-a-real-test-file";
        await Assert.ThrowsExactlyAsync<IOException>(() => _nodes.RecycleFile(path, cancellation.Token));
        Assert.AreEqual(path, _desktop.RecycledPath);
        Assert.AreEqual(cancellation.Token, _desktop.RecycleToken);
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => _nodes.RecycleFile(path, cancellation.Token));
        Assert.AreEqual(1, _desktop.RecycleCalls);
    }

    private sealed class FakeDesktopControl : IDesktopControl
    {
        public Point Mouse { get; set; }
        public Rect Bounds { get; set; }
        public IReadOnlyList<ScreenCaptureInfo> Screens { get; set; } = [];
        public int RecycleCalls { get; private set; }
        public string? RecycledPath { get; private set; }
        public CancellationToken RecycleToken { get; private set; }
        public int MasterVolume { get; set; }
        public bool Muted { get; set; }
        public Point GetMousePosition() => Mouse;
        public IReadOnlyList<ScreenCaptureInfo> GetScreens() => Screens;
        public nint GetForegroundWindow() => 42;
        public bool WindowExists(nint handle) => handle == 42;
        public Rect GetWindowBounds(nint handle) => WindowExists(handle) ? Bounds : throw new ArgumentException();
        public void MoveWindow(nint handle, int x, int y) => Assert.Fail();
        public void ResizeWindow(nint handle, int width, int height) => Assert.Fail();
        public void MaximizeWindow(nint handle) => Assert.Fail();
        public void MinimizeWindow(nint handle) => Assert.Fail();
        public void RestoreWindow(nint handle) => Assert.Fail();
        public void CloseWindow(nint handle) => Assert.Fail();
        public void LockWorkstation() => Assert.Fail();
        public Task RecycleFileAsync(string path, CancellationToken ct)
        {
            RecycleCalls++;
            RecycledPath = path;
            RecycleToken = ct;
            return Task.FromException(new IOException());
        }
    }
}
