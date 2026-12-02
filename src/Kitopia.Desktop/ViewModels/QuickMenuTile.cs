using System.Linq;
using Kitopia.Desktop.Features.QuickMenu;
using Kitopia.Feature.Localization;
using PluginCore;

namespace Kitopia.Desktop.ViewModels;

internal sealed record QuickMenuTile(QuickMenuAction Action, string Name, string IconGlyph, bool IsAvailable)
{
    internal QuickMenuTile(QuickMenuAction action, IAction? registeredAction, bool hasSelectedFiles = true)
        : this(
            action,
            registeredAction is null ? action.ActionId : Lang.Get(registeredAction.Definition.Name),
            registeredAction?.Definition.IconGlyph ?? "\uf37a",
            registeredAction is not null && (hasSelectedFiles || !RequiresFiles(registeredAction)))
    {
    }

    private static bool RequiresFiles(IAction action) => action.Definition.Inputs.Any(input =>
        input.Type == ActionInputType.Files && (input.Required || input.RequestIfMissing));
}
