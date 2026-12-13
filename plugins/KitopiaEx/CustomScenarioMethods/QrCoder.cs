using System;
using System.Threading;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.qr_codes")]
public class QrCoder
{
    [ScenarioMethod("lang.kitopiaex.decode_qr_code", "captureResult=lang.kitopiaex.image_data",
        "return=lang.kitopiaex.qr_code_result", Id = "识别QRCode")]
    public string QRCodeDecode(ScreenCaptureResult captureResult, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (captureResult.Source is null || captureResult.Source.Empty())
        {
            return string.Empty;
        }

        using var qrCodeDetector = new QRCodeDetector();
        var detectAndDecode = qrCodeDetector.DetectAndDecode(captureResult.Source, out var result);
        ct.ThrowIfCancellationRequested();
        if (result.Length == 0)
        {
            return string.Empty;
        }

        return detectAndDecode;
    }

    [ScenarioMethod("lang.kitopiaex.generate_qr_code", "text=lang.kitopiaex.qr_code_result",
        "return=lang.kitopiaex.image_data", Id = "qr.generate")]
    public ScreenCaptureResult GenerateQrCode([SelfInput] string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(text);
        using var encoder = QRCodeEncoder.Create();
        using var modules = new Mat();
        encoder.Encode(text, modules);
        using var bordered = new Mat();
        Cv2.CopyMakeBorder(modules, bordered, 4, 4, 4, 4, BorderTypes.Constant, Scalar.All(255));
        using var scaled = new Mat();
        Cv2.Resize(bordered, scaled, new Size(), 8, 8, InterpolationFlags.Nearest);
        var image = new Mat();
        try
        {
            Cv2.CvtColor(scaled, image, ColorConversionCodes.GRAY2BGRA);
            ct.ThrowIfCancellationRequested();
            return new ScreenCaptureResult { Source = image };
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }
}
