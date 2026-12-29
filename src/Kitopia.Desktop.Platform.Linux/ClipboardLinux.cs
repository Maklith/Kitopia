using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services;
using OpenCvSharp;
using PluginCore;

namespace Kitopia.Desktop.Platform.Linux;

public sealed class ClipboardLinux(IClipboard? clipboard = null) : IClipboardService
{
    private static readonly TimeSpan ClipboardTimeout = TimeSpan.FromSeconds(2);

    private IClipboard? Clipboard => clipboard ??
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.Clipboard;

    public bool HasText() => HasFormat(DataFormat.Text);
    public bool HasFiles() => HasFormat(DataFormat.File);
    public bool HasImage() => HasFormat(DataFormat.Bitmap);

    private bool HasFormat(DataFormat format) =>
        Invoke(async target => (await target.GetDataFormatsAsync()).Contains(format), false);

    public string? GetText() => Invoke<string?>(target => target.TryGetTextAsync(), null);

    public bool SetText(string text) => text is not null && Invoke(async target =>
    {
        await target.SetTextAsync(text);
        return true;
    }, false);

    public IReadOnlyList<string> GetFiles() => Invoke<IReadOnlyList<string>>(async target =>
    {
        IReadOnlyList<IStorageItem>? items = await target.TryGetFilesAsync();
        if (items is null) return [];

        var paths = new List<string>(items.Count);
        foreach (var item in items)
        {
            using (item)
            {
                if (item.TryGetLocalPath() is { Length: > 0 } path) paths.Add(path);
            }
        }
        return paths;
    }, []);

    public Mat? GetImage()
    {
        var png = Invoke<ReadOnlyMemory<byte>>(async target =>
        {
            using var bitmap = await target.TryGetBitmapAsync();
            if (bitmap is null) return default;
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            return stream.GetBuffer().AsMemory(0, checked((int)stream.Length));
        }, default);
        if (png.IsEmpty) return null;

        try
        {
            var image = Cv2.ImDecode(png.Span, ImreadModes.Unchanged);
            if (!image.Empty()) return image;
            image.Dispose();
        }
        catch (Exception exception)
        {
            LogManager.Logger.Warning(exception, "Failed to decode Linux clipboard image");
        }
        return null;
    }

    public async Task<bool> SetImageAsync(ScreenCaptureResult screenCaptureResult)
    {
        try
        {
            var source = screenCaptureResult.Source;
            if (source is null || source.IsDisposed || source.Empty()) return false;
            Cv2.ImEncode(".png", source, out var png);
            if (png.Length == 0) return false;

            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (Clipboard is not { } target) return false;
                // X11 can request the image after the caller has disposed its screenshot.
                var item = new DataTransferItem();
                item.Set(DataFormat.Bitmap, () =>
                {
                    using var stream = new MemoryStream(png, writable: false);
                    return new Bitmap(stream);
                });
                var transfer = new DataTransfer();
                transfer.Add(item);
                await target.SetDataAsync(transfer);
                return true;
            });
        }
        catch (Exception exception)
        {
            LogManager.Logger.Warning(exception, "Failed to set Linux clipboard image");
            return false;
        }
    }

    private T Invoke<T>(Func<IClipboard, Task<T>> operation, T fallback)
    {
        try
        {
            var dispatcher = Dispatcher.UIThread;
            var task = dispatcher.Invoke(() => Clipboard is { } target ? operation(target) : Task.FromResult(fallback),
                DispatcherPriority.Send, CancellationToken.None, ClipboardTimeout).WaitAsync(ClipboardTimeout);
            if (dispatcher.CheckAccess() && !task.IsCompleted)
            {
                // The synchronous SDK can be called on the UI thread. X11 selection replies need its event loop.
                var frame = new DispatcherFrame();
                task.GetAwaiter().OnCompleted(() => frame.Continue = false);
                dispatcher.PushFrame(frame);
                if (!task.IsCompleted) return fallback;
            }
            return task.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            LogManager.Logger.Warning(exception, "Linux clipboard operation failed");
            return fallback;
        }
    }
}
