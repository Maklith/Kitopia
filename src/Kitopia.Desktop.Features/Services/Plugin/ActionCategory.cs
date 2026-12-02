using PluginCore;

namespace Kitopia.Desktop.Features.Services.Plugin;

public sealed class ActionCategory
{
    public required string Name { get; init; }
    public required IReadOnlyList<IAction> Actions { get; init; }
}
