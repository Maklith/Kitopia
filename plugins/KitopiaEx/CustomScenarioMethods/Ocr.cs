using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using KitopiaEx.Ocr;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;
using Point = Avalonia.Point;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.ocr")]
public class Ocr
{
    [ScenarioMethod("lang.kitopiaex.extract_plain_text", "image=lang.kitopiaex.image_data",
        "return=lang.kitopiaex.text", Id = "ocr.text")]
    public static async Task<string> ExtractTextAsync(ScreenCaptureResult image, CancellationToken ct)
    {
        var regions = await RecognizeAsync(image.Source, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return string.Join("\n", regions.Select(region => region.Text));
    }

    [ScenarioMethod("lang.kitopiaex.extract_text", "dResult=lang.kitopiaex.image_data",
        "return=lang.kitopiaex.ocr_result_data", Id = "文字提取")]
    public IEnumerable<OcrResult> OcrImg(ScreenCaptureResult dResult, CancellationToken ct) =>
        OcrImgBaseAsync(dResult.Source, ct).GetAwaiter().GetResult();

    private static Task<IReadOnlyList<OcrTextRegion>> RecognizeAsync(Mat? image, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (image is null || image.IsDisposed || image.Empty())
            throw new ArgumentException(Lang.Get("lang.kitopiaex.no_image_data"), nameof(image));
        if (Kitopia.ServiceProvider.GetService<IOcrService>() is not { IsAvailable: true } service)
            throw new InvalidOperationException(Lang.Get("lang.kitopiaex.the_host_local_ocr_model_is_unavailable"));

        return service.RecognizeAsync(image, ct);
    }

    internal async Task<IEnumerable<OcrResult>> OcrImgBaseAsync(Mat? image, CancellationToken ct)
    {
        var regions = await RecognizeAsync(image, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return regions.Select(region => new OcrResult
        {
            SPoint = new Point(region.Left, region.Top),
            EPoint = new Point(region.Left + region.Width, region.Top + region.Height),
            Text = region.Text
        }).ToArray();
    }

    [ScenarioMethod("lang.kitopiaex.join_ocr_text", "ocrResults=lang.kitopiaex.ocr_result_data",
        "separator=lang.kitopiaex.text_separator", "return=lang.kitopiaex.text", Id = "合并文字提取结果")]
    public string JoinOcrText(IEnumerable<OcrResult> ocrResults, [SelfInput] string separator = "\n",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ocrResults);
        ct.ThrowIfCancellationRequested();
        return string.Join(separator, ocrResults.Select(result =>
        {
            ct.ThrowIfCancellationRequested();
            return result.Text;
        }));
    }

    [ScenarioMethod("lang.kitopiaex.copy_text_to_clipboard", "text=lang.kitopiaex.text", Id = "复制文字到剪贴板")]
    public void CopyTextToClipboard(string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        ct.ThrowIfCancellationRequested();
        if (!Kitopia.ServiceProvider.GetRequiredService<IClipboardService>().SetText(text))
            throw new InvalidOperationException(Lang.Get("lang.kitopiaex.unable_to_copy_text_to_clipboard"));
    }

    [ScenarioMethod("lang.kitopiaex.show_ocr_results", "dResult=lang.kitopiaex.image_data",
        "ocrResults=lang.kitopiaex.ocr_result_data", Id = "文字提取结果显示")]
    public void OcrResultShow(ScreenCaptureResult dResult, IEnumerable<OcrResult> ocrResults, CancellationToken ct)
    {
        if (dResult.Source != null) OcrResultShowBase(dResult.Source, ocrResults, ct);
    }

    internal void OcrResultShowBase(Mat img, IEnumerable<OcrResult> ocrResults, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Dispatcher.UIThread.Invoke(() =>
        {
            ct.ThrowIfCancellationRequested();
            var window = new OcrResultShowWindow();
            Image.UpdateWindowImage(window.Image, img);
            window.ItemsControl.ItemsSource = ocrResults;
            window.Closed += (_, _) => (window.Image.Source as Bitmap)?.Dispose();
            window.Show();
        });
    }

    [Category("lang.kitopiaex.advanced_windows")]
    [ScenarioMethod("lang.kitopiaex.get_ocr_result_window", "return=lang.kitopiaex.ocr_result_window",
        Id = "获取文字提取结果显示实例")]
    public OcrResultShowWindow OcrResultShowIn(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Dispatcher.UIThread.Invoke(() =>
        {
            ct.ThrowIfCancellationRequested();
            var window = new OcrResultShowWindow();
            var registration = ct.Register(() => Dispatcher.UIThread.Post(window.Close));
            window.Closed += (_, _) =>
            {
                registration.Dispose();
                (window.Image.Source as Bitmap)?.Dispose();
            };
            window.Show();
            return window;
        });
    }

    [Category("lang.kitopiaex.advanced_windows")]
    [ScenarioMethod("lang.kitopiaex.set_ocr_results", "imagePin=lang.kitopiaex.ocr_result_window",
        "screenCapture=lang.kitopiaex.image_data", "ocrResults=lang.kitopiaex.ocr_result_data", Id = "设置文字提取结果")]
    public void SetOcrResultShowWindowData(OcrResultShowWindow imagePin, ScreenCaptureResult screenCapture,
        IEnumerable<OcrResult> ocrResults, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (imagePin is null || screenCapture.Source is not { } source) return;
        Dispatcher.UIThread.Invoke(() =>
        {
            ct.ThrowIfCancellationRequested();
            Image.UpdateWindowImage(imagePin.Image, source);
            imagePin.ItemsControl.ItemsSource = ocrResults;
            imagePin.UpdateImageScale();
        });
    }
}
