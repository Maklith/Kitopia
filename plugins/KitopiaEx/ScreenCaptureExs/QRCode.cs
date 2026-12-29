using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KitopiaEx.Actions;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Localization;
using PluginCore.Notifications;

namespace KitopiaEx.ScreenCaptureExs;

public sealed class QRCode : IAction
{
    public ActionDefinition Definition { get; } = new()
    {
        Id = "kitopiaex/qr-code", Name = "lang.kitopiaex.read_qr_code",
        Description = "lang.kitopiaex.select_a_screen_region_read_its_qr_code_and_copy_the_content",
        Category = "lang.kitopia.screenshots_and_images", IconSymbol = 0xf635, Order = 130,
        Surfaces = ActionInputs.CommonSurfaces | ActionSurface.ScreenCapture | ActionSurface.Scenario,
        Inputs = [new("image", ActionInputType.Image, Required: true, RequestIfMissing: true),
            new("capture", ActionInputType.ScreenCapture)]
    };

    public ActionAvailability GetAvailability(ActionContext context) => ActionAvailability.Available;

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context) => ActionInputs.Images(Definition, context);

    public async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var capture = new ScreenCaptureResult { Source = ActionInputs.Image(context) };
        string qrCode;
        try
        {
            qrCode = await Task.Run(() => KitopiaEx.RequiredServices.GetRequiredService<QrCoder>()
                .QRCodeDecode(capture, cancellationToken), cancellationToken);
        }
        finally { GC.KeepAlive(context); }
        cancellationToken.ThrowIfCancellationRequested();
        if (qrCode.Length == 0)
        {
            await Host.NotifyAsync("QRCode", Lang.Get("lang.kitopiaex.no_unique_qr_code_was_detected"), NotificationSeverity.Warning);
            return;
        }
        if (!Host.Require(Kitopia.IClipboardService).SetText(qrCode))
            throw new InvalidOperationException(Lang.Get("lang.kitopiaex.unable_to_copy_text_to_clipboard"));
        await Host.NotifyAsync("QRCode", Lang.Format("lang.kitopiaex.messages.copied_to_clipboard_value", qrCode),
            NotificationSeverity.Success);
    }
}
