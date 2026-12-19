using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

public enum ClipboardContentFormat
{
    [Description("lang.kitopiaex.text")] Text,
    [Description("lang.kitopiaex.utility.paths")] Files,
    [Description("lang.kitopiaex.image")] Image
}

[ScenarioMethodCategory("lang.kitopiaex.utility.interaction")]
public sealed class ClipboardNodes
{
    private static IClipboardService Clipboard => Kitopia.ServiceProvider?.GetService<IClipboardService>() ??
        throw new NotSupportedException(Lang.Get("lang.kitopiaex.utility.clipboard_unavailable"));

    [ScenarioMethod("lang.kitopiaex.utility.clipboard_has_format", "format=lang.kitopiaex.utility.format",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.result", Id = "clipboard.has-format")]
    public static bool HasFormat([SelfInput] ClipboardContentFormat format = ClipboardContentFormat.Text,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return format switch
        {
            ClipboardContentFormat.Text => Clipboard.HasText(),
            ClipboardContentFormat.Files => Clipboard.HasFiles(),
            ClipboardContentFormat.Image => Clipboard.HasImage(),
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
    }

    [ScenarioMethod("lang.kitopiaex.utility.clipboard_wait", "timeout=lang.kitopiaex.utility.timeout",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.result", Id = "clipboard.wait-change")]
    public static async Task<bool> WaitForChange([SelfInput] int timeout = 5000, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(timeout);
        if (timeout == 0) return false;
        var clipboard = Clipboard;
        var timer = Stopwatch.StartNew();
        var text = clipboard.GetText();
        var paths = clipboard.GetFiles().ToArray();
        using var image = clipboard.HasImage() ? ReadImage(clipboard) : null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = timeout - timer.ElapsedMilliseconds;
            if (remaining <= 0) return false;
            await Task.Delay((int)Math.Min(remaining, 200), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (text != clipboard.GetText() || !paths.SequenceEqual(clipboard.GetFiles())) return true;
            if (clipboard.HasImage() != (image is not null)) return true;
            if (image is null) continue;
            using var current = ReadImage(clipboard);
            if (image.Size() != current.Size() || image.Type() != current.Type() ||
                Cv2.Norm(image, current, NormTypes.L2) != 0) return true;
        }
    }

    [ScenarioMethod("lang.kitopiaex.utility.clipboard_clear", "ct=lang.kitopiaex.utility.cancellation", Id = "clipboard.clear")]
    public static Task Clear(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // The SDK has no clear operation. Require host clipboard support before using the window API.
        _ = Clipboard;
        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var clipboard = DesktopInteractionNodes.ActiveWindow()?.Clipboard ??
                throw new NotSupportedException(Lang.Get("lang.kitopiaex.utility.clipboard_unavailable"));
            await clipboard.ClearAsync();
        });
    }

    [ScenarioMethod("lang.kitopiaex.utility.clipboard_save", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.clipboard_snapshot", Id = "clipboard.save")]
    public static ClipboardSnapshot Save(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var clipboard = Clipboard;
        if (clipboard.HasFiles())
        {
            var paths = clipboard.GetFiles().ToArray();
            if (paths.Length > 0) return new ClipboardSnapshot { Paths = paths };
        }
        else if (clipboard.HasImage())
        {
            using var image = ReadImage(clipboard);
            if (Cv2.ImEncode(".png", image, out var png))
            {
                ct.ThrowIfCancellationRequested();
                return new ClipboardSnapshot { Png = png };
            }
        }
        else if (clipboard.GetText() is { } text)
            return new ClipboardSnapshot { Text = text };

        throw new InvalidOperationException(Lang.Get("lang.kitopiaex.utility.clipboard_empty"));
    }

    private static Mat ReadImage(IClipboardService clipboard)
    {
        var image = clipboard.GetImage();
        try
        {
            if (image is null || image.IsDisposed || image.Empty())
                throw new InvalidOperationException(Lang.Get("lang.kitopiaex.utility.no_clipboard_image"));
            OpenCvNodes.CheckSize(image.Width, image.Height);
            if (image.Type() != MatType.CV_8UC1 && image.Type() != MatType.CV_8UC3 && image.Type() != MatType.CV_8UC4)
                throw new InvalidOperationException(Lang.Get("lang.kitopiaex.opencv.pixel_format"));
            return image;
        }
        catch
        {
            image?.Dispose();
            throw;
        }
    }

    [ScenarioMethod("lang.kitopiaex.utility.clipboard_restore", "snapshot=lang.kitopiaex.utility.clipboard_snapshot",
        "ct=lang.kitopiaex.utility.cancellation", Id = "clipboard.restore")]
    public static async Task Restore(ClipboardSnapshot snapshot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(snapshot);
        var clipboard = Clipboard;
        try
        {
            if (snapshot.Paths is { } paths)
            {
                await new DesktopInteractionNodes().CopyFiles(paths, ct).ConfigureAwait(false);
                return;
            }
            if (snapshot.Png is { } png)
            {
                using var image = Cv2.ImDecode(png, ImreadModes.Unchanged);
                ct.ThrowIfCancellationRequested();
                // SetImageAsync borrows the pixels and cannot be cancelled. Keep them alive until it completes.
                if (!image.Empty() && await clipboard.SetImageAsync(new ScreenCaptureResult { Source = image }).ConfigureAwait(false))
                    return;
            }
            else if (snapshot.Text is { } text && clipboard.SetText(text)) return;
        }
        catch (Exception)
        {
            // Storage provider errors can contain private paths. Never forward those exceptions to the run log.
            ct.ThrowIfCancellationRequested();
        }
        throw new InvalidOperationException(Lang.Get("lang.kitopiaex.utility.clipboard_restore_failed"));
    }
}
