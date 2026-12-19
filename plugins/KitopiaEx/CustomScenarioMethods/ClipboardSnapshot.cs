using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

// Only scenario connections carry this value. Do not expose payloads to JSON, previews or log destructuring.
public sealed class ClipboardSnapshot
{
    internal ClipboardSnapshot() { }

    internal string? Text { get; init; }
    internal string[]? Paths { get; init; }
    internal byte[]? Png { get; init; }

    public override string ToString() => Lang.Get("lang.kitopiaex.utility.clipboard_snapshot");
}
