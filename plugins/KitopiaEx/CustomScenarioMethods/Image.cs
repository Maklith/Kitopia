// Author: liaom
// SolutionName: Kitopia
// ProjectName: KitopiaEx
// FileName:Image.cs
// Date: 2025/12/29 10:12
// FileEffect:

using System;
using System.ComponentModel;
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

public enum ImageSaveConflict
{
    [Description("lang.kitopiaex.image_save.rename")] Rename,
    [Description("lang.kitopiaex.image_save.fail")] Fail,
    [Description("lang.kitopiaex.image_save.overwrite")] Overwrite
}

[ScenarioMethodCategory("lang.kitopiaex.image")]
public class Image
{
    [ScenarioMethod("lang.kitopiaex.save_image_to_selected_location", "captureResult=lang.kitopiaex.image_data",
        "path=lang.kitopiaex.save_path", "return=lang.kitopiaex.saved_path", Id = "保存图片到指定位置")]
    public string SaveImageToPath(ScreenCaptureResult captureResult, [SelfInput] string path, CancellationToken ct) =>
        Save(captureResult, path ?? "", ImageSaveConflict.Overwrite, false, ct);

    [ScenarioMethod("lang.kitopiaex.save_image_and_open_containing_folder", "captureResult=lang.kitopiaex.image_data",
        "path=lang.kitopiaex.save_path", "return=lang.kitopiaex.saved_path", Id = "保存图片到指定位置并打开保存目录")]
    public string SaveImageToPathAndOpenFolder(ScreenCaptureResult captureResult, [SelfInput] string path, CancellationToken ct) =>
        Save(captureResult, path ?? "", ImageSaveConflict.Overwrite, true, ct);

    [ScenarioMethod("lang.kitopiaex.image_save", "captureResult=lang.kitopiaex.image_data",
        "path=lang.kitopiaex.optional_save_path", "conflict=lang.kitopiaex.image_save.conflict",
        "openFolder=lang.kitopiaex.image_save.open_folder", "return=lang.kitopiaex.saved_path", Id = "image.save")]
    public static string Save(ScreenCaptureResult captureResult, [SelfInput] string? path = null,
        [SelfInput] ImageSaveConflict conflict = ImageSaveConflict.Rename, [SelfInput] bool openFolder = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Only an omitted path requests automatic naming. A cancelled picker supplies empty text.
        if (path is not null && string.IsNullOrWhiteSpace(path)) return "";
        if (captureResult.Source is null)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.cannot_save_an_empty_image"), nameof(captureResult));
        if (!Enum.IsDefined(conflict)) throw new ArgumentOutOfRangeException(nameof(conflict));
        path = path is null ? ScreenCaptureExs.SaveImageToFile.GetSavePath() : Path.GetFullPath(path);
        var imageTool = Host.Services.GetRequiredService<IImageTool>();
        if (conflict == ImageSaveConflict.Overwrite)
        {
            var saved = openFolder ? imageTool.SaveImageAndOpenTheFolder(captureResult.Source, path)
                : imageTool.SaveImage(captureResult.Source, path);
            if (!saved)
                throw new IOException(Lang.Format("lang.kitopiaex.messages.unable_to_save_the_capture_to_value", path));
            return path;
        }

        // IImageTool overwrites existing files. Publish a sibling file with a no-replace move instead.
        var directory = Path.GetDirectoryName(path)!;
        var extension = Path.GetExtension(path);
        var name = Path.GetFileNameWithoutExtension(path);
        var temporary = Path.Combine(directory, $".kitopia-{Guid.NewGuid():N}{extension}");
        try
        {
            if (!imageTool.SaveImage(captureResult.Source, temporary))
                throw new IOException(Lang.Format("lang.kitopiaex.messages.unable_to_save_the_capture_to_value", path));
            for (var suffix = 2; ; suffix++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    File.Move(temporary, path);
                    break;
                }
                catch (IOException) when (conflict == ImageSaveConflict.Rename && Path.Exists(path))
                {
                    path = Path.Combine(directory, $"{name}_{suffix}{extension}");
                }
            }
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
        if (openFolder) new FileNodes().Reveal(path, ct);
        return path;
    }

    [ScenarioMethod("lang.kitopiaex.copy_image_to_clipboard", "captureResult=lang.kitopiaex.image_data", Id = "复制图片到剪贴板")]
    public async Task CopyImageToClipboard(ScreenCaptureResult captureResult, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (captureResult.Source is not { } source)
        {
            throw new ArgumentException(Lang.Get("lang.kitopiaex.cannot_copy_an_empty_image_to_the_clipboard"), nameof(captureResult));
        }
        var clipboardService = Host.Services.GetRequiredService<IClipboardService>();
        var write = ct.CanBeCanceled ? WriteSnapshotAsync() : clipboardService.SetImageAsync(captureResult);
        var copied = await write.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!copied)
        {
            throw new InvalidOperationException(Lang.Get("lang.kitopiaex.unable_to_copy_the_image_to_the_clipboard"));
        }

        async Task<bool> WriteSnapshotAsync()
        {
            // Cancellation ends the scenario's wait, not the OS write or its borrow of the pixels.
            using var pixels = source.Clone();
            ct.ThrowIfCancellationRequested();
            try
            {
                return await clipboardService.SetImageAsync(captureResult with { Source = pixels }).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // Observe a late clipboard failure after the scenario has stopped waiting.
                throw new OperationCanceledException(ct);
            }
        }
    }

    internal static void UpdateWindowImage(Avalonia.Controls.Image target, Mat source)
    {
        if (source.IsDisposed || source.Empty() ||
            (source.Type() != MatType.CV_8UC4 && source.Type() != MatType.CV_8UC3 && source.Type() != MatType.CV_8UC1))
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
            using var destination = Mat.WrapPixelData(source.Height, source.Width, MatType.CV_8UC4,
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
