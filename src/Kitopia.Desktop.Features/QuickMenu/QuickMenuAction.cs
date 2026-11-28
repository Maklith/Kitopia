using Kitopia.Desktop.Features.Services.Plugin;

namespace Kitopia.Desktop.Features.QuickMenu;

public sealed record QuickMenuAction(string Source, string Id)
{
    public static readonly QuickMenuAction FilePreview = new(PluginOverall.BuiltInFeatureSource, KitopiaFeatures.FilePreviewFeatureId);
    public static readonly QuickMenuAction FileLocksmith = new(PluginOverall.BuiltInFeatureSource, "file-locksmith");
    public static readonly QuickMenuAction LanFileShare = new(PluginOverall.BuiltInFeatureSource, "lan-file-share");

    public bool RequiresSelectedFiles => this == FilePreview || this == FileLocksmith || this == LanFileShare;

    public FeatureInfo? Resolve(IEnumerable<FeatureInfo> features) =>
        features.FirstOrDefault(feature => feature.Source == Source && feature.Id == Id);
}
