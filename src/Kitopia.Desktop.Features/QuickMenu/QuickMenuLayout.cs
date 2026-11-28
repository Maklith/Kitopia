using PluginCore;

namespace Kitopia.Desktop.Features.QuickMenu;

public sealed record QuickMenuLayout
{
    public Dictionary<string, QuickMenuAction[]> Applications { get; init; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["explorer"] = [QuickMenuAction.FilePreview, QuickMenuAction.FileLocksmith, QuickMenuAction.LanFileShare]
    };

    public IReadOnlyList<QuickMenuAction> GetApplicationActions(string processName)
    {
        var key = HotKeyModel.NormalizeProcessName(processName);
        foreach (var (name, actions) in Applications)
        {
            if (string.Equals(HotKeyModel.NormalizeProcessName(name), key, StringComparison.OrdinalIgnoreCase)) return actions;
        }
        return [];
    }

    public string[] GetConfiguredProcesses() => Applications
        .Where(entry => entry.Value.Length > 0)
        .Select(entry => HotKeyModel.NormalizeProcessName(entry.Key))
        .Where(processName => processName.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();
}
