using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using KitopiaEx.Actions;
using KitopiaEx.CustomScenarioMethods;
using PluginCore;

namespace KitopiaEx.ScreenCaptureExs;

public sealed class ImagePin : IAction
{
    public ActionDefinition Definition { get; } = new()
    {
        Id = "kitopiaex/image-pin", Name = "lang.kitopiaex.pin_captured_image",
        Description = "lang.kitopiaex.select_a_screen_region_and_pin_it_in_a_movable_window",
        Category = "lang.kitopia.screenshots_and_images", IconSymbol = 0xf602, Order = 140,
        Surfaces = ActionInputs.CommonSurfaces | ActionSurface.ScreenCapture | ActionSurface.Scenario,
        Inputs = [new("image", ActionInputType.Image, Required: true, RequestIfMissing: true),
            new("capture", ActionInputType.ScreenCapture)]
    };

    public ActionAvailability GetAvailability(ActionContext context) => ActionInputs.ImageAvailability(context);

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context) => ActionInputs.Images(Definition, context);

    public async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = ActionInputs.Image(context);
                var imagePin = new global::KitopiaEx.ImagePin.ImagePin();
                try
                {
                    Image.UpdateWindowImage(imagePin.Image, source);
                    if (context.GetValue("capture") is ScreenCaptureResult capture && capture.Source != null &&
                        capture.Info.RequestRect is { } rect)
                    {
                        imagePin.Position = new PixelPoint(rect.X, rect.Y);
                        imagePin.Width = rect.Width / imagePin.DesktopScaling;
                        imagePin.Height = rect.Height / imagePin.DesktopScaling;
                    }
                    else
                    {
                        imagePin.Width = source.Width / imagePin.DesktopScaling;
                        imagePin.Height = source.Height / imagePin.DesktopScaling;
                    }
                    imagePin.Show();
                }
                catch
                {
                    imagePin.Close();
                    throw;
                }
            });
        }
        finally { GC.KeepAlive(context); }
    }
}
