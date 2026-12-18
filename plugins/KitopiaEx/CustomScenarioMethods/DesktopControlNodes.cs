using System;
using System.ComponentModel.DataAnnotations;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.desktop")]
public sealed class DesktopControlNodes
{
    private const string Handle = "handle=lang.kitopiaex.utility.window";
    private const string X = "X=lang.kitopiaex.opencv.x";
    private const string Y = "Y=lang.kitopiaex.opencv.y";
    private const string Width = "Width=lang.kitopiaex.opencv.width";
    private const string Height = "Height=lang.kitopiaex.opencv.height";

    private static IDesktopControl Control(CancellationToken ct, nint? handle = null)
    {
        ct.ThrowIfCancellationRequested();
        var control = Kitopia.ServiceProvider?.GetService<IDesktopControl>() ??
            throw new PlatformNotSupportedException(Lang.Get("lang.kitopiaex.desktop.unsupported"));
        if (handle == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.window_required"), nameof(handle));
        return control;
    }

    [AutoUnbox]
    public sealed record Position([property: AutoUnboxProperty] int X, [property: AutoUnboxProperty] int Y);

    [AutoUnbox]
    public sealed record Dimensions([property: AutoUnboxProperty] int Width, [property: AutoUnboxProperty] int Height);

    [AutoUnbox]
    public sealed record Bounds([property: AutoUnboxProperty] int X, [property: AutoUnboxProperty] int Y,
        [property: AutoUnboxProperty] int Width, [property: AutoUnboxProperty] int Height);

    [AutoUnbox]
    public sealed record ScreenResult([property: AutoUnboxProperty] int Index, [property: AutoUnboxProperty] ScreenCaptureInfo Screen,
        [property: AutoUnboxProperty] int X, [property: AutoUnboxProperty] int Y,
        [property: AutoUnboxProperty] int Width, [property: AutoUnboxProperty] int Height);

    [ScenarioMethod("lang.kitopiaex.desktop.mouse_position", X, Y, Id = "mouse.position")]
    public Position GetMousePosition(CancellationToken ct = default)
    {
        var point = Control(ct).GetMousePosition();
        return new Position(point.X, point.Y);
    }

    [ScenarioMethod("lang.kitopiaex.desktop.foreground", "return=lang.kitopiaex.utility.window", Id = "window.foreground")]
    public nint GetForegroundWindow(CancellationToken ct = default) => Control(ct).GetForegroundWindow();

    [ScenarioMethod("lang.kitopiaex.desktop.exists", Handle, "return=lang.kitopiaex.utility.result", Id = "window.exists")]
    public bool WindowExists(nint handle, CancellationToken ct = default) => Control(ct).WindowExists(handle);

    [ScenarioMethod("lang.kitopiaex.desktop.bounds", Handle, X, Y, Width, Height, Id = "window.bounds")]
    public Bounds GetWindowBounds(nint handle, CancellationToken ct = default)
    {
        var bounds = Control(ct, handle).GetWindowBounds(handle);
        return new Bounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    [ScenarioMethod("lang.kitopiaex.desktop.move", Handle, "x=lang.kitopiaex.opencv.x", "y=lang.kitopiaex.opencv.y",
        Id = "window.move")]
    public void MoveWindow(nint handle, [SelfInput] int x = 0, [SelfInput] int y = 0, CancellationToken ct = default) =>
        Control(ct, handle).MoveWindow(handle, x, y);

    [ScenarioMethod("lang.kitopiaex.desktop.resize", Handle, "width=lang.kitopiaex.opencv.width",
        "height=lang.kitopiaex.opencv.height", Id = "window.resize")]
    public void ResizeWindow(nint handle, [SelfInput] int width = 1280, [SelfInput] int height = 720,
        CancellationToken ct = default)
    {
        var control = Control(ct, handle);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        control.ResizeWindow(handle, width, height);
    }

    [ScenarioMethod("lang.kitopiaex.desktop.maximize", Handle, Id = "window.maximize")]
    public void MaximizeWindow(nint handle, CancellationToken ct = default) => Control(ct, handle).MaximizeWindow(handle);

    [ScenarioMethod("lang.kitopiaex.desktop.minimize", Handle, Id = "window.minimize")]
    public void MinimizeWindow(nint handle, CancellationToken ct = default) => Control(ct, handle).MinimizeWindow(handle);

    [ScenarioMethod("lang.kitopiaex.desktop.restore", Handle, Id = "window.restore")]
    public void RestoreWindow(nint handle, CancellationToken ct = default) => Control(ct, handle).RestoreWindow(handle);

    [ScenarioMethod("lang.kitopiaex.desktop.close", Handle, Id = "window.close")]
    public void CloseWindow(nint handle, CancellationToken ct = default) => Control(ct, handle).CloseWindow(handle);

    [ScenarioMethod("lang.kitopiaex.desktop.get_volume", "return=lang.kitopiaex.desktop.volume", Id = "audio.get-volume")]
    public int GetVolume(CancellationToken ct = default) => Control(ct).MasterVolume;

    [ScenarioMethod("lang.kitopiaex.desktop.set_volume", "volume=lang.kitopiaex.desktop.volume", Id = "audio.set-volume")]
    public void SetVolume([SelfInput] int volume = 50, CancellationToken ct = default)
    {
        var control = Control(ct);
        ArgumentOutOfRangeException.ThrowIfNegative(volume);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volume, 100);
        control.MasterVolume = volume;
    }

    [ScenarioMethod("lang.kitopiaex.desktop.get_mute", "return=lang.kitopiaex.desktop.muted", Id = "audio.get-mute")]
    public bool GetMute(CancellationToken ct = default) => Control(ct).Muted;

    [ScenarioMethod("lang.kitopiaex.desktop.set_mute", "muted=lang.kitopiaex.desktop.muted", Id = "audio.set-mute")]
    public void SetMute([SelfInput] bool muted = true, CancellationToken ct = default) => Control(ct).Muted = muted;

    [ScenarioMethod("lang.kitopiaex.desktop.lock", Id = "system.lock")]
    public void LockWorkstation(CancellationToken ct = default) => Control(ct).LockWorkstation();

    [ScenarioMethod("lang.kitopiaex.desktop.list_screens", "return=lang.kitopiaex.desktop.screens", Id = "screen.list")]
    public IReadOnlyList<ScreenCaptureInfo> GetScreens(CancellationToken ct = default) => Control(ct).GetScreens();

    [ScenarioMethod("lang.kitopiaex.desktop.primary_size", Width, Height, Id = "screen.primary-size")]
    public Dimensions GetPrimaryScreenSize(CancellationToken ct = default)
    {
        // The Windows primary display starts at the virtual desktop origin, not necessarily at list index zero.
        foreach (var screen in GetScreens(ct))
            if (screen.ScreenInfo is { X: 0, Y: 0, Width: > 0, Height: > 0 } bounds)
                return new Dimensions(bounds.Width, bounds.Height);
        throw new InvalidOperationException(Lang.Get("lang.kitopiaex.desktop.no_screen"));
    }

    [ScenarioMethod("lang.kitopiaex.desktop.mouse_screen", "Index=lang.kitopiaex.utility.index",
        "Screen=lang.kitopiaex.capture_region_information", X, Y, Width, Height, Id = "screen.at-mouse")]
    public ScreenResult GetMouseScreen(CancellationToken ct = default)
    {
        var control = Control(ct);
        var point = control.GetMousePosition();
        var screens = control.GetScreens();
        for (var i = 0; i < screens.Count; i++)
        {
            if (screens[i].ScreenInfo is not { } bounds || point.X < bounds.X || point.Y < bounds.Y ||
                point.X >= (long)bounds.X + bounds.Width || point.Y >= (long)bounds.Y + bounds.Height) continue;
            return new ScreenResult(i, screens[i], bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }
        throw new InvalidOperationException(Lang.Get("lang.kitopiaex.desktop.no_screen"));
    }

    [ScenarioMethod("lang.kitopiaex.desktop.recycle", "path=lang.kitopiaex.utility.path", Id = "file.recycle")]
    public Task RecycleFile([SelfInput, Required] string path = "", CancellationToken ct = default)
    {
        var control = Control(ct);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return control.RecycleFileAsync(path, ct);
    }
}
