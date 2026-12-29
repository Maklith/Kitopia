using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Plugin;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using SharpHook;
using SharpHook.Data;
using SharpHook.Testing;
using PluginHost = PluginCore.Kitopia;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class DesktopAutomationNodeTests
{
    private readonly Desktop _desktop = new();
    private readonly TestGlobalHook _hook = new() { RaiseMouseClicked = false };
    private IServiceProvider? _original;
    private ServiceProvider _services = null!;

    [TestInitialize]
    public void Initialize()
    {
        _original = PluginHost.ServiceProvider;
        _services = new ServiceCollection().AddSingleton<IWindowTool>(_desktop).AddSingleton<IDesktopControl>(_desktop)
            .AddSingleton<IEventSimulator>(_hook).BuildServiceProvider();
        PluginHost.ServiceProvider = _services;
    }

    [TestCleanup]
    public void Cleanup()
    {
        PluginHost.ServiceProvider = _original;
        _services.Dispose();
        _hook.Dispose();
    }

    [TestMethod]
    public void StaticNodes_GenerateLocalizedPortsWithoutPluginRegistration()
    {
        var ids = new HashSet<string>();
        var keys = new HashSet<string>();
        foreach (var type in new[] { typeof(WindowAutomationNodes), typeof(ProcessNodes), typeof(ForegroundInputNodes) })
        {
            Assert.IsTrue(type.IsPublic && !type.IsAbstract);
            keys.Add(type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name);
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var attribute = method.GetCustomAttribute<ScenarioMethodAttribute>()!;
                Assert.AreEqual(typeof(CancellationToken), method.GetParameters()[^1].ParameterType);
                Assert.IsTrue(ids.Add(attribute.Id!), method.Name);
                keys.Add(attribute.Name);
                keys.Add(attribute.Name + ".description");
                var node = new ScenarioMethod(method, new PluginLocalInfo(), attribute, ScenarioMethodType.PluginMethod, _services)
                    .GenerateNode();
                foreach (var port in node.Input.Skip(1).Concat(node.Output.Skip(1)))
                {
                    Assert.IsNotNull(port.Title, method.Name);
                    keys.Add(port.Title);
                }
            }
        }
        CollectionAssert.AreEquivalent(new[] { "window.wait-appear", "window.wait-close", "window.wait-focus", "window.list",
            "window.find-by-process", "window.wait-process", "window.to-screen", "mouse.click-at", "keyboard.type-text",
            "process.running", "process.list", "process.wait-exit", "process.start" }, ids.ToArray());
        foreach (var culture in new[] { "zh-CN", "en-US" })
        {
            using var stream = typeof(ProcessNodes).Assembly.GetManifestResourceStream($"KitopiaEx.lang.{culture}.json");
            using var labels = JsonDocument.Parse(stream!);
            foreach (var key in keys)
                Assert.IsTrue(labels.RootElement.TryGetProperty(key, out var value) && !string.IsNullOrWhiteSpace(value.GetString()),
                    $"{culture}: {key}");
        }
    }

    [TestMethod]
    public async Task WindowWaits_CheckOnceOnZeroAndObserveCancellation()
    {
        Assert.AreEqual((nint)42, await WindowAutomationNodes.WaitForWindow("EDIT", 0));
        Assert.AreEqual((nint)0, await WindowAutomationNodes.WaitForWindow("absent", 0));
        Assert.AreEqual((nint)42, await WindowAutomationNodes.WaitForProcessWindow("My.Editor.exe", 0));
        Assert.AreEqual((nint)0, await WindowAutomationNodes.WaitForProcessWindow("editor", 0));
        Assert.IsTrue(await WindowAutomationNodes.WaitForFocus(42, 0));
        Assert.IsFalse(await WindowAutomationNodes.WaitForFocus(43, 0));
        Assert.IsTrue(await WindowAutomationNodes.WaitForClose(99, 0));
        Assert.IsFalse(await WindowAutomationNodes.WaitForClose(42, 0));
        await Assert.ThrowsAsync<ArgumentException>(() => WindowAutomationNodes.WaitForClose(0));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => WindowAutomationNodes.WaitForWindow("edit", -1));
        using var cancel = new CancellationTokenSource();
        var wait = WindowAutomationNodes.WaitForFocus(43, ct: cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => wait);
    }

    [TestMethod]
    public void WindowQueries_MatchExactProcessAndKeepIndicesAligned()
    {
        var windows = WindowAutomationNodes.GetWindows();
        CollectionAssert.AreEqual(new nint[] { 42, 43 }, windows.Handles.ToArray());
        CollectionAssert.AreEqual(new[] { "Editor", "Browser" }, windows.Titles.ToArray());
        CollectionAssert.AreEqual(new[] { "My.Editor", "" }, windows.ProcessNames.ToArray());
        Assert.AreEqual((nint)42, WindowAutomationNodes.FindByProcess("my.editor.EXE"));
        Assert.AreEqual((nint)0, WindowAutomationNodes.FindByProcess("editor"));
        Assert.ThrowsExactly<ArgumentException>(() => WindowAutomationNodes.FindByProcess(".exe"));
        Assert.AreEqual(new DesktopControlNodes.Position(-90, 31), WindowAutomationNodes.ToScreen(42, 10, 1));
        Assert.ThrowsExactly<OverflowException>(() => WindowAutomationNodes.ToScreen(42, int.MinValue, 0));
    }

    [TestMethod]
    public void ClickAt_ValidatesBeforeMovingAndReleasesAfterPress()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ForegroundInputNodes.ClickAt(1, 2, 4));
        Assert.ThrowsExactly<OverflowException>(() => ForegroundInputNodes.ClickAt(1, 32768));
        Assert.ThrowsExactly<OperationCanceledException>(() => ForegroundInputNodes.ClickAt(1, 2, ct: new(true)));
        Assert.IsEmpty(_hook.SimulatedEvents);
        ForegroundInputNodes.ClickAt(-10, 15, 2);
        var events = _hook.SimulatedEvents.ToArray();
        Assert.AreEqual(3, events.Length);
        Assert.AreEqual((short)-10, events[0].Mouse.X);
        Assert.AreEqual((short)15, events[0].Mouse.Y);
        Assert.AreEqual(EventType.MousePressed, events[1].Type);
        Assert.AreEqual(EventType.MouseReleased, events[2].Type);
        Assert.AreEqual((MouseButton)2, events[2].Mouse.Button);
    }

    [TestMethod]
    public void TypeText_SendsLiteralUnicodeOnlyWithForegroundAndReportsFailure()
    {
        _desktop.Foreground = 0;
        Assert.ThrowsExactly<InvalidOperationException>(() => ForegroundInputNodes.TypeText("no target"));
        _desktop.Foreground = 42;
        Assert.ThrowsExactly<ArgumentException>(() => ForegroundInputNodes.TypeText("a\nb"));
        Assert.ThrowsExactly<OperationCanceledException>(() => ForegroundInputNodes.TypeText("a", new(true)));
        ForegroundInputNodes.TypeText("中文 Ctrl+S {Enter}");
        _hook.SimulateTextEntryResult = UioHookResult.Failure;
        Assert.ThrowsExactly<InvalidOperationException>(() => ForegroundInputNodes.TypeText("error"));
        Assert.AreEqual("中文 Ctrl+S {Enter}", _hook.SimulatedText.Single());
    }

    [TestMethod]
    public async Task ProcessQueries_FindCurrentProcessAndNeverStopItOnTimeoutOrCancellation()
    {
        using var current = Process.GetCurrentProcess();
        Assert.IsTrue(ProcessNodes.IsRunning(current.ProcessName + ".exe"));
        var processes = ProcessNodes.GetProcesses();
        Assert.AreEqual(processes.Ids.Count, processes.Names.Count);
        var index = Array.IndexOf(processes.Ids.ToArray(), current.Id);
        Assert.IsTrue(index >= 0);
        Assert.AreEqual(current.ProcessName, processes.Names[index]);
        Assert.IsFalse(await ProcessNodes.WaitForExit(current.Id, 0));
        Assert.IsFalse(await ProcessNodes.WaitForExit(current.Id, 10));
        using var cancel = new CancellationTokenSource();
        var wait = ProcessNodes.WaitForExit(current.Id, ct: cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => wait);
        Assert.IsFalse(current.HasExited);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => ProcessNodes.WaitForExit(0));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => ProcessNodes.WaitForExit(current.Id, -1));
    }

    [TestMethod]
    public async Task StartApplication_ValidatesArgumentsAndReturnsWaitablePid()
    {
        var executable = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "where.exe") : "/bin/true";
        Assert.ThrowsExactly<OperationCanceledException>(() => ProcessNodes.StartApplication(executable, ct: new(true)));
        Assert.ThrowsExactly<ArgumentException>(() => ProcessNodes.StartApplication("relative.exe"));
        Assert.ThrowsExactly<ArgumentException>(() => ProcessNodes.StartApplication(executable, "[null]"));
        Assert.ThrowsExactly<JsonException>(() => ProcessNodes.StartApplication(executable, "[123]"));
        var pid = ProcessNodes.StartApplication(executable, OperatingSystem.IsWindows() ? "[\"/Q\",\"kitopia-test-noop\"]" : "[]");
        Assert.IsTrue(pid > 0);
        Assert.IsTrue(await ProcessNodes.WaitForExit(pid));
    }

    private sealed class Desktop : IDesktopControl, IWindowTool
    {
        public nint Foreground { get; set; } = 42;
        public nint GetForegroundWindow() => Foreground;
        public bool WindowExists(nint handle) => handle is 42 or 43;
        public Rect GetWindowBounds(nint handle) => new(-100, 30, 300, 200);
        public IEnumerable<WindowInfo> GetAllWindows() =>
        [
            new() { Hwnd = 42, Title = "Editor", ModuleFileName = @"C:\apps\My.Editor.exe" },
            new() { Hwnd = 43, Title = "Browser", ModuleFileName = "" }
        ];

        Window? IWindowTool.GetForegroundWindow() => throw new NotSupportedException();
        public void SetForegroundWindow(nint hWnd) => Assert.Fail();
        public void MoveWindowToMouseScreenCenter(Window window) => Assert.Fail();
        public void SetWindowTopMost(nint hWnd, bool topMost) => Assert.Fail();
        public void SelectAndSetWindowTopMost() => Assert.Fail();
        public Bitmap? GetWindowIcon(nint hWnd) => throw new NotSupportedException();
        public int MasterVolume { get; set; }
        public bool Muted { get; set; }
        public System.Drawing.Point GetMousePosition() => throw new NotSupportedException();
        public IReadOnlyList<ScreenCaptureInfo> GetScreens() => throw new NotSupportedException();
        public void MoveWindow(nint handle, int x, int y) => Assert.Fail();
        public void ResizeWindow(nint handle, int width, int height) => Assert.Fail();
        public void MaximizeWindow(nint handle) => Assert.Fail();
        public void MinimizeWindow(nint handle) => Assert.Fail();
        public void RestoreWindow(nint handle) => Assert.Fail();
        public void CloseWindow(nint handle) => Assert.Fail();
        public void LockWorkstation() => Assert.Fail();
        public Task RecycleFileAsync(string path, CancellationToken ct) => throw new NotSupportedException();
    }
}
