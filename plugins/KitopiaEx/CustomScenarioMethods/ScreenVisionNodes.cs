using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;
using Rect = PluginCore.Rect;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.screenshot")]
public sealed class ScreenVisionNodes
{
    private const string Index = "index=lang.kitopiaex.utility.index";
    private const string Screen = "Screen=lang.kitopiaex.vision.screen";
    private const string IndexOutput = "Index=lang.kitopiaex.utility.index";
    private const string X = "X=lang.kitopiaex.vision.desktop_x";
    private const string Y = "Y=lang.kitopiaex.vision.desktop_y";
    private const string Width = "Width=lang.kitopiaex.opencv.width";
    private const string Height = "Height=lang.kitopiaex.opencv.height";
    private const string Image = "return=lang.kitopiaex.image_data";
    private const string DesktopX = "x=lang.kitopiaex.vision.desktop_x";
    private const string DesktopY = "y=lang.kitopiaex.vision.desktop_y";
    private const string Area = "area=lang.kitopiaex.capture_region_information";
    private const string Timeout = "timeout=lang.kitopiaex.utility.timeout";
    private const string Interval = "interval=lang.kitopiaex.vision.interval";
    private const string Found = "Found=lang.kitopiaex.opencv.found";
    private const string CenterX = "X=lang.kitopiaex.vision.center_x";
    private const string CenterY = "Y=lang.kitopiaex.vision.center_y";
    private const string Red = "Red=lang.kitopiaex.opencv.red";
    private const string Green = "Green=lang.kitopiaex.opencv.green";
    private const string Blue = "Blue=lang.kitopiaex.opencv.blue";
    private const string Alpha = "Alpha=lang.kitopiaex.vision.alpha";
    private const string Hex = "Hex=lang.kitopiaex.vision.hex";

    [ScenarioMethod("lang.kitopiaex.vision.by_index", Index, IndexOutput, Screen, X, Y, Width, Height, Id = "screen.by-index")]
    public static DesktopControlNodes.ScreenResult GetScreenByIndex([SelfInput] int index = 0, CancellationToken ct = default) =>
        GetScreenAt(Manager(ct).GetAllScreenInfo(), index, ct);

    [ScenarioMethod("lang.kitopiaex.vision.at", "screens=lang.kitopiaex.desktop.screens", Index, IndexOutput, Screen,
        X, Y, Width, Height, Id = "screen.at")]
    public static DesktopControlNodes.ScreenResult GetScreenAt(IReadOnlyList<ScreenCaptureInfo> screens,
        [SelfInput] int index = 0, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(screens);
        if ((uint)index >= (uint)screens.Count)
            throw new ArgumentOutOfRangeException(nameof(index), Lang.Get("lang.kitopiaex.desktop.no_screen"));
        var screen = screens[index];
        var bounds = ScreenBounds(screen);
        return new DesktopControlNodes.ScreenResult(index, screen, bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    [ScenarioMethod("lang.kitopiaex.vision.capture_screen", "screen=lang.kitopiaex.vision.screen", Image, Id = "capture.screen")]
    public static ScreenCaptureResult CaptureScreen(ScreenCaptureInfo screen, CancellationToken ct = default)
    {
        var manager = Manager(ct);
        var bounds = ScreenBounds(screen);
        return Capture(manager, screen with { RequestRect = new Rect(0, 0, bounds.Width, bounds.Height) }, ct);
    }

    [ScenarioMethod("lang.kitopiaex.vision.capture_window", "handle=lang.kitopiaex.utility.window", Image, Id = "capture.window")]
    public static ScreenCaptureResult CaptureWindow(nint handle, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (handle == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.window_required"), nameof(handle));
        var manager = Manager(ct);
        var window = manager.GetAllWindowInfo().Find(item => item.Hwnd == handle);
        if (window.Hwnd != handle) throw new InvalidOperationException(Lang.Get("lang.kitopiaex.vision.window_changed"));
        var screen = Locate(manager, window.Rect, ct);
        return Capture(manager, screen with
        {
            ScreenCaptureType = ScreenCaptureType.窗口, WindowInfo = window, RequestRect = window.Rect
        }, ct);
    }

    [ScenarioMethod("lang.kitopiaex.vision.capture_region", DesktopX, DesktopY, "width=lang.kitopiaex.opencv.width",
        "height=lang.kitopiaex.opencv.height", Image, Id = "capture.region")]
    public static ScreenCaptureResult CaptureRegion([SelfInput] int x = 0, [SelfInput] int y = 0,
        [SelfInput] int width = 100, [SelfInput] int height = 100, CancellationToken ct = default)
    {
        var manager = Manager(ct);
        var region = new Rect(x, y, width, height);
        var screen = Locate(manager, region, ct);
        var bounds = screen.ScreenInfo!.Value;
        return Capture(manager, screen with { RequestRect = new Rect(x - bounds.X, y - bounds.Y, width, height) }, ct);
    }

    private static IScreenCaptureManager Manager(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Kitopia.ServiceProvider?.GetService<IScreenCaptureManager>() ??
            throw new PlatformNotSupportedException(Lang.Get("lang.kitopiaex.desktop.unsupported"));
    }

    private static Rect ScreenBounds(ScreenCaptureInfo screen) =>
        screen.ScreenCaptureType == ScreenCaptureType.屏幕 && screen.ScreenInfo is { Width: > 0, Height: > 0 } bounds
            ? bounds : throw new ArgumentException(Lang.Get("lang.kitopiaex.vision.invalid_area"), nameof(screen));

    private static bool Contains(Rect bounds, Rect region) => region.Width > 0 && region.Height > 0 &&
        region.X >= bounds.X && region.Y >= bounds.Y &&
        (long)region.X + region.Width <= (long)bounds.X + bounds.Width &&
        (long)region.Y + region.Height <= (long)bounds.Y + bounds.Height;

    private static ScreenCaptureInfo Locate(IScreenCaptureManager manager, Rect region, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var screen in manager.GetAllScreenInfo())
            if (screen.ScreenInfo is { } bounds && Contains(bounds, region)) return screen;
        throw new ArgumentOutOfRangeException(nameof(region), Lang.Get("lang.kitopiaex.vision.invalid_area"));
    }

    private static ScreenCaptureResult Capture(IScreenCaptureManager manager, ScreenCaptureInfo target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var frame = manager.CaptureScreenBytes(target);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (frame.Source is not { IsDisposed: false } source || source.Empty())
                throw new InvalidOperationException(Lang.Get("lang.kitopiaex.no_image_data"));
            if (target.ScreenCaptureType == ScreenCaptureType.窗口)
            {
                // Single-shot WGC can substitute a window by title/process. Never pass that frame downstream.
                if (frame.Info.ScreenCaptureType != ScreenCaptureType.窗口 || frame.Info.WindowInfo?.Hwnd != target.WindowInfo?.Hwnd)
                    throw new InvalidOperationException(Lang.Get("lang.kitopiaex.vision.window_changed"));
            }
            else if (frame.Info.ScreenCaptureType != ScreenCaptureType.屏幕 || frame.Info.ScreenInfo != target.ScreenInfo ||
                     frame.Info.RequestRect != target.RequestRect || target.RequestRect is not { } rect ||
                     source.Width != rect.Width || source.Height != rect.Height)
                throw new InvalidOperationException(Lang.Get("lang.kitopiaex.vision.invalid_area"));
            return frame;
        }
        catch
        {
            frame.Source?.Dispose();
            throw;
        }
    }

    [AutoUnbox]
    public sealed record Match([property: AutoUnboxProperty] bool Found, [property: AutoUnboxProperty] int X,
        [property: AutoUnboxProperty] int Y, [property: AutoUnboxProperty] int Width, [property: AutoUnboxProperty] int Height);

    [ScenarioMethod("lang.kitopiaex.vision.wait_image", Area, "template=lang.kitopiaex.opencv.template",
        "minimumScore=lang.kitopiaex.opencv.minimum_score", Timeout, Interval, Found, CenterX, CenterY, Width, Height,
        Id = "wait.image")]
    public static async Task<Match> WaitForImage(ScreenCaptureInfo area, ScreenCaptureResult template,
        [SelfInput] double minimumScore = 0.95, [SelfInput] int timeout = 5000, [SelfInput] int interval = 200,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        OpenCvNodes.CheckRange(minimumScore, 0, 1);
        Mat? sample = null;
        try
        {
            return await WaitAsync(area, timeout, interval, ct, (frame, token) =>
            {
                // Prepare on the first frame so conversion stays within the wait deadline.
                sample ??= OpenCvNodes.PrepareTemplate(template, token);
                var match = OpenCvNodes.MatchPreparedTemplate(frame, sample, minimumScore, token);
                return ValueTask.FromResult<Rect?>(match.Found ? new Rect(match.X, match.Y, match.Width, match.Height) : null);
            }).ConfigureAwait(false);
        }
        finally
        {
            sample?.Dispose();
        }
    }

    [ScenarioMethod("lang.kitopiaex.vision.wait_text", Area, "text=lang.kitopiaex.utility.text", Timeout, Interval,
        Found, CenterX, CenterY, Width, Height, Id = "wait.text")]
    public static Task<Match> WaitForText(ScreenCaptureInfo area, [SelfInput, Required] string text = "",
        [SelfInput] int timeout = 10000, [SelfInput] int interval = 500, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (Kitopia.ServiceProvider?.GetService<IOcrService>() is not { IsAvailable: true } ocr)
            throw new InvalidOperationException(Lang.Get("lang.kitopiaex.the_host_local_ocr_model_is_unavailable"));
        return WaitAsync(area, timeout, interval, ct, async (frame, token) =>
        {
            var regions = await ocr.RecognizeAsync(frame.Source!, token).ConfigureAwait(false);
            foreach (var region in regions)
                if (region.Text.Contains(text, StringComparison.OrdinalIgnoreCase))
                    return new Rect(region.Left, region.Top, region.Width, region.Height);
            return null;
        });
    }

    private static async Task<Match> WaitAsync(ScreenCaptureInfo area, int timeout, int interval, CancellationToken ct,
        Func<ScreenCaptureResult, CancellationToken, ValueTask<Rect?>> find)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeout);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(interval);
        var bounds = ScreenBounds(area);
        var full = new Rect(0, 0, bounds.Width, bounds.Height);
        var crop = area.RequestRect ?? full;
        if (!Contains(full, crop)) throw new ArgumentException(Lang.Get("lang.kitopiaex.vision.invalid_area"), nameof(area));
        area.RequestRect = crop;
        var manager = Manager(ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        try
        {
            while (true)
            {
                var frame = await NextFrameAsync(manager, area, token).ConfigureAwait(false);
                using (frame.Source)
                {
                    token.ThrowIfCancellationRequested();
                    var match = await find(frame, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    // ScreenInfo and RequestRect are physical pixels, not Avalonia logical units.
                    if (match is { } hit && Contains(new Rect(0, 0, crop.Width, crop.Height), hit))
                        return new Match(true, checked(bounds.X + crop.X + hit.X + hit.Width / 2),
                            checked(bounds.Y + crop.Y + hit.Y + hit.Height / 2), hit.Width, hit.Height);
                }
                await Task.Delay(interval, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            return new Match(false, 0, 0, 0, 0);
        }
    }

    private static async Task<ScreenCaptureResult> NextFrameAsync(IScreenCaptureManager manager, ScreenCaptureInfo area,
        CancellationToken ct)
    {
        // The SDK capture is synchronous and cannot be interrupted. Keep ownership of late frames on the worker.
        var completion = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = ct.Register(() => completion.TrySetCanceled(ct));
        _ = Task.Run(() =>
        {
            try
            {
                var frame = Capture(manager, area, ct);
                if (!completion.TrySetResult(frame)) frame.Source?.Dispose();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        });
        return await completion.Task.ConfigureAwait(false);
    }

    [AutoUnbox]
    public sealed record Pixel([property: AutoUnboxProperty] int Red, [property: AutoUnboxProperty] int Green,
        [property: AutoUnboxProperty] int Blue, [property: AutoUnboxProperty] int Alpha, [property: AutoUnboxProperty] string Hex);

    [ScenarioMethod("lang.kitopiaex.vision.pixel", "image=lang.kitopiaex.image_data", "x=lang.kitopiaex.opencv.x",
        "y=lang.kitopiaex.opencv.y", Red, Green, Blue, Alpha, Hex, Id = "image.pixel")]
    public static Pixel GetPixel(ScreenCaptureResult image, [SelfInput] int x = 0, [SelfInput] int y = 0,
        CancellationToken ct = default)
    {
        using var source = OpenCvNodes.Bgra(image, ct);
        OpenCvNodes.CheckRange(x, 0, source.Width - 1);
        OpenCvNodes.CheckRange(y, 0, source.Height - 1);
        var color = source.At<Vec4b>(y, x);
        return new Pixel(color.Item2, color.Item1, color.Item0, color.Item3, $"#{color.Item2:X2}{color.Item1:X2}{color.Item0:X2}");
    }

    [ScenarioMethod("lang.kitopiaex.vision.desktop_pixel", DesktopX, DesktopY, Red, Green, Blue, Alpha, Hex, Id = "screen.pixel")]
    public static Pixel GetDesktopPixel([SelfInput] int x = 0, [SelfInput] int y = 0, CancellationToken ct = default)
    {
        var frame = CaptureRegion(x, y, 1, 1, ct);
        using (frame.Source) return GetPixel(frame, ct: ct);
    }
}
