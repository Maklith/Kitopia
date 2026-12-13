using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenCvSharp;
using PluginCore;
using PluginCore.Localization;
using PluginCore.SearchWindow.InputData;

namespace KitopiaEx.Actions;

internal static class ActionInputs
{
    // Window launchers stay on interactive surfaces. Only opt in to scenarios for intentional UI nodes.
    internal const ActionSurface CommonSurfaces = ActionSurface.Home | ActionSurface.Search | ActionSurface.QuickMenu;

    internal static IReadOnlyList<string> Files(ActionContext context) =>
        context.GetValue<IReadOnlyList<string>>("files") ??
        context.GetValue<IReadOnlyList<InputData>>("inputs")?
            .Where(input => input.InputType is InputType.文件 or InputType.目录)
            .Select(input => input.Data).OfType<string>().ToArray() ?? [];

    internal static bool HasImage(ActionContext context) =>
        context.GetValue<Mat>("image") != null ||
        context.GetValue("capture") is ScreenCaptureResult { Source: not null } ||
        context.GetValue<IReadOnlyList<InputData>>("inputs")?.Any(input =>
            input.InputType == InputType.图像 && input.Data is Mat) == true;

    internal static ActionAvailability ImageAvailability(ActionContext context) =>
        context.Origin == ActionOrigin.Scenario && !HasImage(context)
            ? ActionAvailability.Unavailable(Lang.Get("lang.kitopiaex.no_image_data"))
            : ActionAvailability.Available;

    internal static Mat Image(ActionContext context) =>
        context.GetValue<Mat>("image") ??
        (context.GetValue("capture") is ScreenCaptureResult capture ? capture.Source : null) ??
        context.GetValue<IReadOnlyList<InputData>>("inputs")?
            .Where(input => input.InputType == InputType.图像).Select(input => input.Data).OfType<Mat>().FirstOrDefault()
        ?? throw new ArgumentException(Lang.Get("lang.kitopiaex.no_image_data"), nameof(context));

    internal static IReadOnlyDictionary<string, object?> Bind(ActionContext context, string name, object value)
    {
        var values = context.Values.ToDictionary(pair => pair.Key, pair => pair.Value);
        values[name] = value;
        return values;
    }

    internal static IEnumerable<ActionSuggestion> Named(ActionDefinition definition, ActionContext context)
    {
        var name = Lang.Get(definition.Name);
        var idQuery = context.Query;
        var matchesId = idQuery is { } value && value.Contains('/') &&
                        definition.Id.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (context.MatchesQuery(name) || matchesId)
            yield return new ActionSuggestion(definition.Name, context.Values, definition.Description, definition.IconSymbol);
    }

    internal static IEnumerable<ActionSuggestion> Images(ActionDefinition definition, ActionContext context)
    {
        if (context.GetValue<Mat>("image") is { } image)
        {
            yield return new ActionSuggestion(definition.Name, Bind(context, "image", image),
                IconSymbol: definition.IconSymbol);
            yield break;
        }
        if (context.GetValue("capture") is ScreenCaptureResult { Source: { } source })
        {
            yield return new ActionSuggestion(definition.Name, Bind(context, "image", source),
                IconSymbol: definition.IconSymbol);
            yield break;
        }
        var inputs = context.GetValue<IReadOnlyList<InputData>>("inputs");
        var found = false;
        if (inputs != null)
            for (var index = 0; index < inputs.Count; index++)
                if (inputs[index] is { InputType: InputType.图像, Data: Mat mat })
                {
                    found = true;
                    // Retain the input owners as well as the borrowed Mat until execution completes.
                    yield return new ActionSuggestion(definition.Name, Bind(context, "image", mat),
                        IconSymbol: definition.IconSymbol, OnlyKey: $"{definition.Id}/{index}");
                }
        if (!found)
            foreach (var suggestion in Named(definition, context))
                yield return suggestion;
    }

    internal static string[] ExistingFiles(ActionContext context, Func<string, bool> supported,
        bool includeDirectories = false) =>
        Files(context).Where(path => includeDirectories && Directory.Exists(path) || File.Exists(path) && supported(path))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
}
