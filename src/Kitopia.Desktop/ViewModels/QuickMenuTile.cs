using Kitopia.Desktop.Features.QuickMenu;
using Kitopia.Desktop.Features.Services.Plugin;

namespace Kitopia.Desktop.ViewModels;

internal sealed record QuickMenuTile(QuickMenuAction Action, string Name, string IconGlyph, bool IsAvailable)
{
    internal QuickMenuTile(QuickMenuAction action, FeatureInfo? feature, bool contextAvailable = true)
        : this(action, feature?.Name ?? action.Id, feature?.IconGlyph ?? "\uf37a",
            feature is not null && (!action.RequiresSelectedFiles || contextAvailable))
    {
    }
}
