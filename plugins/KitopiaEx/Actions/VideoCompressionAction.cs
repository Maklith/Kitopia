using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KitopiaEx.VideoCompression;
using PluginCore;
using PluginCore.Localization;

namespace KitopiaEx.Actions;

public sealed class VideoCompressionAction : IAction
{
    public ActionDefinition Definition { get; } = new()
    {
        Id = "kitopiaex/video-compression", Name = "lang.kitopiaex.video_compression.title",
        Description = "lang.kitopiaex.video_compression.description", Category = "lang.kitopia.screenshots_and_images",
        IconSymbol = 0xF850, Order = 170, Surfaces = ActionInputs.CommonSurfaces | ActionSurface.Explorer,
        Inputs = [new("files", ActionInputType.Files, Multiple: true)]
    };

    public ActionAvailability GetAvailability(ActionContext context) => KitopiaEx.Ffmpeg != null
        ? ActionAvailability.Available
        : ActionAvailability.Unavailable(Lang.Get("lang.kitopiaex.video_compression.ffmpeg_missing"));

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
    {
        var paths = ActionInputs.ExistingFiles(context, VideoCompressor.IsSupported);
        return paths.Length > 0
            ? [new ActionSuggestion(Definition.Name, ActionInputs.Bind(context, "files", paths), IconSymbol: Definition.IconSymbol)]
            : ActionInputs.Named(Definition, context);
    }

    public async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await VideoCompressionWindow.OpenFilesAsync(ActionInputs.Files(context));
        cancellationToken.ThrowIfCancellationRequested();
    }
}
