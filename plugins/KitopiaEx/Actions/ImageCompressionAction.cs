using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KitopiaEx.ImageCompression;
using OpenCvSharp;
using PluginCore;
using PluginCore.Localization;

namespace KitopiaEx.Actions;

public sealed class ImageCompressionAction : IAction
{
    public ActionDefinition Definition { get; } = new()
    {
        Id = "kitopiaex/image-compression", Name = "lang.kitopiaex.compression.title",
        Description = "lang.kitopiaex.compression.description", Category = "lang.kitopia.screenshots_and_images",
        IconSymbol = 0xEA14, Order = 160,
        Surfaces = ActionInputs.CommonSurfaces | ActionSurface.Explorer | ActionSurface.ScreenCapture,
        Inputs = [new("files", ActionInputType.Files, Multiple: true), new("image", ActionInputType.Image),
            new("capture", ActionInputType.ScreenCapture)]
    };

    public ActionAvailability GetAvailability(ActionContext context) => KitopiaEx.Ffmpeg != null
        ? ActionAvailability.Available
        : ActionAvailability.Unavailable(Lang.Get("lang.kitopiaex.compression.ffmpeg_missing"));

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
    {
        var paths = ActionInputs.ExistingFiles(context, ImageCompressor.IsSupported);
        if (paths.Length > 0)
        {
            yield return new ActionSuggestion(Definition.Name, ActionInputs.Bind(context, "files", paths),
                IconSymbol: Definition.IconSymbol);
            yield break;
        }
        foreach (var suggestion in ActionInputs.Images(Definition, context))
            yield return suggestion;
    }

    public async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var paths = ActionInputs.Files(context);
            byte[]? bytes = null;
            if (paths.Count == 0 && (context.GetValue<Mat>("image") != null ||
                context.GetValue("capture") is ScreenCaptureResult { Source: not null } ||
                context.GetValue<IReadOnlyList<PluginCore.SearchWindow.InputData.InputData>>("inputs")?.Any(
                    input => input.InputType == PluginCore.SearchWindow.InputData.InputType.图像) == true))
                Cv2.ImEncode(".png", ActionInputs.Image(context), out bytes);
            await ImageCompressionWindow.OpenFilesAsync(paths, bytes);
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally { GC.KeepAlive(context); }
    }
}
