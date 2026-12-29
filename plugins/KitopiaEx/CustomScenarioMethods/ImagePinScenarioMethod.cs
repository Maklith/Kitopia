using System.Threading;
using Avalonia.Threading;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.advanced_windows")]
public class ImagePinScenarioMethod
{
    [ScenarioMethod("lang.kitopiaex.create_pinned_image_window", "return=lang.kitopiaex.pinned_image_window",
        Id = "创建图片置顶窗口")]
    public ImagePin.ImagePin? OcrResultShow(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Dispatcher.UIThread.Invoke(() =>
        {
            ct.ThrowIfCancellationRequested();
            var window = new ImagePin.ImagePin();
            var registration = ct.Register(() => Dispatcher.UIThread.Post(window.Close));
            window.Closed += (_, _) => registration.Dispose();
            window.Show();
            return window;
        });
    }

    [ScenarioMethod("lang.kitopiaex.set_pinned_window_image", "imagePin=lang.kitopiaex.pinned_image_window",
        "screenCapture=lang.kitopiaex.image_data", Id = "设置置顶窗口图片")]
    public void SetImagePin(ImagePin.ImagePin? imagePin, ScreenCaptureResult screenCapture, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (imagePin is null || screenCapture.Source is not { } source) return;
        Dispatcher.UIThread.Invoke(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (imagePin.Content is Avalonia.Controls.Image target)
                Image.UpdateWindowImage(target, source);
        });
    }
}
