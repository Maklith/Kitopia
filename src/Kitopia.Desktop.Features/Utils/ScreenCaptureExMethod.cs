using PluginCore;

namespace Kitopia.Desktop.Features.Utils;

public class ScreenCaptureExMethod
{
    public required Action<ScreenCaptureResult> Action { get; set; }
    public required string Description { get; set; }
    public int Symbol { get; set; }
}