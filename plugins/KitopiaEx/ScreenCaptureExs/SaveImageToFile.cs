using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using KitopiaEx.Actions;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Localization;

namespace KitopiaEx.ScreenCaptureExs;

public sealed class SaveImageToFile : IAction
{
    public ActionDefinition Definition { get; } = new()
    {
        Id = "kitopiaex/save-captured-image", Name = "lang.kitopiaex.save_image_locally",
        Description = "lang.kitopiaex.select_a_screen_region_save_it_to_downloads_and_open_its_location",
        Category = "lang.kitopia.screenshots_and_images", IconSymbol = 0xE357, Order = 150,
        Surfaces = ActionInputs.CommonSurfaces | ActionSurface.ScreenCapture,
        Inputs = [new("image", ActionInputType.Image, Required: true, RequestIfMissing: true),
            new("capture", ActionInputType.ScreenCapture)]
    };

    public ActionAvailability GetAvailability(ActionContext context) => ActionAvailability.Available;

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context) => ActionInputs.Images(Definition, context);

    public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var image = ActionInputs.Image(context);
            var path = GetSavePath();
            if (!Host.Services.GetRequiredService<IImageTool>().SaveImageAndOpenTheFolder(image, path))
                throw new IOException(Lang.Format("lang.kitopiaex.messages.unable_to_save_the_capture_to_value", path));
            return ValueTask.CompletedTask;
        }
        finally { GC.KeepAlive(context); }
    }

    internal static string DefaultDirectory => Config.INSTANCE?.ImageSaveDirectory is { } directory &&
        !string.IsNullOrWhiteSpace(directory)
        ? directory
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    internal static string GetSavePath()
    {
        var directory = Path.GetFullPath(DefaultDirectory);
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"Kitopia{Guid.NewGuid():N}.png");
    }
}
