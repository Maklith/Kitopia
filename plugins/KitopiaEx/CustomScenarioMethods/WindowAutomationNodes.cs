using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.windows")]
public sealed class WindowAutomationNodes
{
    private const string Handle = "handle=lang.kitopiaex.utility.window";
    private const string Timeout = "timeout=lang.kitopiaex.utility.timeout";
    private const string Cancellation = "ct=lang.kitopiaex.utility.cancellation";
    private const string Result = "return=lang.kitopiaex.utility.result";

    [ScenarioMethod("lang.kitopiaex.window.wait_appear", "title=lang.kitopiaex.utility.title", Timeout, Cancellation,
        "return=lang.kitopiaex.utility.window", Id = "window.wait-appear")]
    public static async Task<nint> WaitForWindow([SelfInput, Required] string title = "", [SelfInput] int timeout = 5000,
        CancellationToken ct = default)
    {
        var windows = new WindowNodes();
        nint handle = 0;
        await WaitUntil(() => (handle = windows.Find(title, ct)) != 0, timeout, ct).ConfigureAwait(false);
        return handle;
    }

    [ScenarioMethod("lang.kitopiaex.window.wait_close", Handle, Timeout, Cancellation, Result, Id = "window.wait-close")]
    public static Task<bool> WaitForClose(nint handle, [SelfInput] int timeout = 5000, CancellationToken ct = default)
    {
        RequireHandle(handle);
        var desktop = new DesktopControlNodes();
        return WaitUntil(() => !desktop.WindowExists(handle, ct), timeout, ct);
    }

    [ScenarioMethod("lang.kitopiaex.window.wait_focus", Handle, Timeout, Cancellation, Result, Id = "window.wait-focus")]
    public static Task<bool> WaitForFocus(nint handle, [SelfInput] int timeout = 5000, CancellationToken ct = default)
    {
        RequireHandle(handle);
        var desktop = new DesktopControlNodes();
        return WaitUntil(() => desktop.GetForegroundWindow(ct) == handle, timeout, ct);
    }

    private static async Task<bool> WaitUntil(Func<bool> condition, int timeout, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(timeout);
        var timer = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var matched = condition();
            ct.ThrowIfCancellationRequested();
            if (matched) return true;
            var remaining = timeout - timer.ElapsedMilliseconds;
            if (remaining <= 0) return false;
            await Task.Delay((int)Math.Min(remaining, 100), ct).ConfigureAwait(false);
        }
    }

    [AutoUnbox]
    public sealed record WindowList([property: AutoUnboxProperty] IReadOnlyList<nint> Handles,
        [property: AutoUnboxProperty] IReadOnlyList<string> Titles,
        [property: AutoUnboxProperty] IReadOnlyList<string> ProcessNames);

    [ScenarioMethod("lang.kitopiaex.window.list", Cancellation, "Handles=lang.kitopiaex.window.handles",
        "Titles=lang.kitopiaex.window.titles", "ProcessNames=lang.kitopiaex.process.names", Id = "window.list")]
    public static WindowList GetWindows(CancellationToken ct = default)
    {
        List<nint> handles = [];
        List<string> titles = [], names = [];
        foreach (var window in EnumerateWindows(ct))
        {
            handles.Add(window.Hwnd);
            titles.Add(window.Title ?? "");
            names.Add(HotKeyModel.NormalizeProcessName(window.ModuleFileName ?? ""));
        }
        return new WindowList(handles, titles, names);
    }

    [ScenarioMethod("lang.kitopiaex.window.find_process", "name=lang.kitopiaex.process.name", Cancellation,
        "return=lang.kitopiaex.utility.window", Id = "window.find-by-process")]
    public static nint FindByProcess([SelfInput, Required] string name = "", CancellationToken ct = default)
    {
        var target = ProcessNodes.NormalizeName(name);
        foreach (var window in EnumerateWindows(ct))
            if (string.Equals(HotKeyModel.NormalizeProcessName(window.ModuleFileName ?? ""), target,
                    StringComparison.OrdinalIgnoreCase))
                return window.Hwnd;
        return 0;
    }

    [ScenarioMethod("lang.kitopiaex.window.wait_process", "name=lang.kitopiaex.process.name", Timeout, Cancellation,
        "return=lang.kitopiaex.utility.window", Id = "window.wait-process")]
    public static async Task<nint> WaitForProcessWindow([SelfInput, Required] string name = "", [SelfInput] int timeout = 5000,
        CancellationToken ct = default)
    {
        nint handle = 0;
        await WaitUntil(() => (handle = FindByProcess(name, ct)) != 0, timeout, ct).ConfigureAwait(false);
        return handle;
    }

    private static IEnumerable<WindowInfo> EnumerateWindows(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tool = Kitopia.ServiceProvider?.GetService<IWindowTool>() ??
            throw new PlatformNotSupportedException(Lang.Get("lang.kitopiaex.desktop.unsupported"));
        foreach (var window in tool.GetAllWindows())
        {
            ct.ThrowIfCancellationRequested();
            if (window.Hwnd != 0) yield return window;
        }
    }

    private static void RequireHandle(nint handle)
    {
        if (handle == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.window_required"), nameof(handle));
    }

    [ScenarioMethod("lang.kitopiaex.window.to_screen", Handle, "x=lang.kitopiaex.window.x", "y=lang.kitopiaex.window.y",
        Cancellation, "X=lang.kitopiaex.window.screen_x", "Y=lang.kitopiaex.window.screen_y", Id = "window.to-screen")]
    public static DesktopControlNodes.Position ToScreen(nint handle, [SelfInput] int x = 0, [SelfInput] int y = 0,
        CancellationToken ct = default)
    {
        var bounds = new DesktopControlNodes().GetWindowBounds(handle, ct);
        return new DesktopControlNodes.Position(checked(bounds.X + x), checked(bounds.Y + y));
    }
}
