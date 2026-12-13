// Author: liaom
// SolutionName: Kitopia
// ProjectName: KitopiaEx
// FileName:Image.cs
// Date: 2025/12/29 10:12
// FileEffect:

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.image")]
public class Image
{
    [ScenarioMethod("lang.kitopiaex.save_image_to_selected_location", "captureResult=lang.kitopiaex.image_data",
        "path=lang.kitopiaex.save_path", "return=lang.kitopiaex.saved_path", Id = "保存图片到指定位置")]
    public string SaveImageToPath(ScreenCaptureResult captureResult, [SelfInput] string path, CancellationToken ct) =>
        Save(captureResult, path, false, ct);

    [ScenarioMethod("lang.kitopiaex.save_image_and_open_containing_folder", "captureResult=lang.kitopiaex.image_data",
        "path=lang.kitopiaex.save_path", "return=lang.kitopiaex.saved_path", Id = "保存图片到指定位置并打开保存目录")]
    public string SaveImageToPathAndOpenFolder(ScreenCaptureResult captureResult, [SelfInput] string path, CancellationToken ct) =>
        Save(captureResult, path, true, ct);

    internal static string Save(ScreenCaptureResult captureResult, string path, bool openFolder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = Path.GetFullPath(path);
        if (captureResult.Source == null)
        {
            throw new ArgumentException(Lang.Get("lang.kitopiaex.cannot_save_an_empty_image"), nameof(captureResult));
        }
        var imageTool = Kitopia.ServiceProvider.GetRequiredService<IImageTool>();
        var saved = openFolder ? imageTool.SaveImageAndOpenTheFolder(captureResult.Source, path)
            : imageTool.SaveImage(captureResult.Source, path);
        if (!saved)
            throw new IOException(Lang.Format("lang.kitopiaex.messages.unable_to_save_the_capture_to_value", path));
        return path;
    }

    [ScenarioMethod("lang.kitopiaex.copy_image_to_clipboard", "captureResult=lang.kitopiaex.image_data", Id = "复制图片到剪贴板")]
    public async Task CopyImageToClipboard(ScreenCaptureResult captureResult, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (captureResult.Source == null)
        {
            throw new ArgumentException(Lang.Get("lang.kitopiaex.cannot_copy_an_empty_image_to_the_clipboard"), nameof(captureResult));
        }
        var clipboardService = Kitopia.ServiceProvider.GetRequiredService<IClipboardService>();
        if (!await clipboardService.SetImageAsync(captureResult).WaitAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException(Lang.Get("lang.kitopiaex.unable_to_copy_the_image_to_the_clipboard"));
        }
    }

    internal static void UpdateWindowImage(Avalonia.Controls.Image target, Mat source)
    {
        if (source.Empty() || (source.Type() != MatType.CV_8UC4 && source.Type() != MatType.CV_8UC3 &&
                               source.Type() != MatType.CV_8UC1))
            throw new ArgumentException(Lang.Get("lang.kitopiaex.no_image_data"), nameof(source));

        var previous = target.Source as WriteableBitmap;
        var size = new PixelSize(source.Width, source.Height);
        var bitmap = previous is not null && previous.PixelSize == size
            ? previous
            : new WriteableBitmap(size, new Avalonia.Vector(96, 96), PixelFormat.Bgra8888);
        try
        {
            // Both cropped inputs and the locked bitmap can have padding between rows.
            using var pixels = bitmap.Lock();
            using var destination = Mat.FromPixelData(source.Height, source.Width, MatType.CV_8UC4,
                pixels.Address, pixels.RowBytes);
            if (source.Channels() == 4) source.CopyTo(destination);
            else Cv2.CvtColor(source, destination,
                source.Channels() == 1 ? ColorConversionCodes.GRAY2BGRA : ColorConversionCodes.BGR2BGRA);
        }
        catch
        {
            if (bitmap != previous) bitmap.Dispose();
            throw;
        }

        if (bitmap == previous) target.InvalidateVisual();
        else
        {
            target.Source = bitmap;
            previous?.Dispose();
        }
    }
}
