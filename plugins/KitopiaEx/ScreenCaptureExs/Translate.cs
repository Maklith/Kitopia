using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KitopiaEx.Actions;
using KitopiaEx.Translate;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Localization;

namespace KitopiaEx.ScreenCaptureExs;

public sealed class Translate : IAction
{
    public ActionDefinition Definition { get; } = new()
    {
        Id = "kitopiaex/screenshot-translate", Name = "lang.kitopiaex.translate",
        Description = "lang.kitopiaex.select_a_screen_region_recognize_its_text_and_translate_to_simplified_chinese",
        Category = "lang.kitopia.screenshots_and_images", IconSymbol = 0xf834, Order = 120,
        Surfaces = ActionInputs.CommonSurfaces | ActionSurface.ScreenCapture,
        Inputs = [new("image", ActionInputType.Image, Required: true, RequestIfMissing: true),
            new("capture", ActionInputType.ScreenCapture)]
    };

    public ActionAvailability GetAvailability(ActionContext context) =>
        Kitopia.ServiceProvider?.GetService<IOcrService>() is { IsAvailable: true }
            ? ActionAvailability.Available
            : ActionAvailability.Unavailable(Lang.Get("lang.kitopiaex.the_host_local_ocr_model_is_unavailable"));

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context) => ActionInputs.Images(Definition, context);

    public async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var image = ActionInputs.Image(context);
            var services = KitopiaEx.RequiredServices;
            var service = services.GetRequiredService<CustomScenarioMethods.Ocr>();
            var results = await service.OcrImgBaseAsync(image, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var translator = services.GetRequiredService<CustomScenarioMethods.Translate>();
            var translated = await translator.TranslateOcrResults(results, SourceTranslateLang.自动检测,
                TargetTranslateLang.简体中文, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                service.OcrResultShowBase(image, translated, cancellationToken);
            });
        }
        finally { GC.KeepAlive(context); }
    }
}
