using System.Text.Json;
using System.Text.Json.Nodes;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using NuGet.Versioning;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.Media;

namespace Kitopia.Desktop.Features.CustomScenario;

public static class ScenarioDependencies
{
    private const string Host = "Kitopia";
    private const string Extensions = PluginReleaseRules.HostBundledPluginNameSign;
    private const string Media = PluginReleaseRules.HostBundledFfmpegPluginNameSign;
    private const string AnyVersion = "[0.0.0-0,)";

    private static string DefaultRange(NuGetVersion version) =>
        $"[{version.ToNormalizedString()},{(long)version.Major + 1}.0.0-0)";

    private static string? ActionId(ScenarioMethodNode node) =>
        !string.IsNullOrEmpty(node.ScenarioMethod.ValueName) ? node.ScenarioMethod.ValueName :
        node.Input.Count > 1 && !node.Input[1].IsConnected ? node.Input[1].InputObject.Value as string : null;

    private static string MediaRange =>
        PluginManager.GetPluginLocalInfoByPlgStr(Extensions)?.PluginBaseInfo.OptionalDependencies?
            .GetValueOrDefault(Media) ?? "[1.0.0,2.0.0)";

    private static bool NeedsMedia(string sign, string? id) =>
        sign == Extensions && id?.StartsWith("ffmpeg.", StringComparison.Ordinal) == true;

    public static Dictionary<string, string> Collect(CustomScenario graph, IEnumerable<CustomScenarioValue>? inputs = null)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal) { [Host] = DefaultRange(ConfigManger.Version) };
        var manager = ServiceManager.Services?.GetService<IPluginManger>();
        var embedded = ServiceManager.Services?.GetService<ICustomScenarioPluginIntegration>() is null;
        var registry = ServiceManager.Services?.GetService<IActionRegistry>();
        void Add(string? sign, string? version = null)
        {
            if (string.IsNullOrEmpty(sign) || result.ContainsKey(sign)) return;
            version = PluginManager.GetPluginLocalInfoByPlgStr(sign)?.PluginBaseInfo.Version ?? version;
            result.Add(sign, NuGetVersion.TryParse(version, out var parsed) ? DefaultRange(parsed) : AnyVersion);
        }
        void AddType(Type? type)
        {
            if (type is null || manager is null) return;
            if (manager.GetPluginInfo(type) is { } plugin) Add(plugin.NameSign, plugin.Version);
            foreach (var argument in type.GenericTypeArguments) AddType(argument);
        }

        foreach (var trigger in graph.AutoTriggers)
            if (CustomScenarioGlobe.Triggers.TryGetValue(trigger, out var info) && !embedded) Add(info.PluginInfo);
        foreach (var value in (inputs ?? graph.InputValue.Values).Concat(graph.Values.Values).Concat(graph.TempValue.Values))
        {
            AddType(value.SerializeType);
            if (value.ShowType != value.SerializeType) AddType(value.ShowType);
        }
        foreach (var node in graph.Nodes.OfType<ScenarioMethodNode>())
        {
            var method = node.ScenarioMethod;
            if (method?.PluginInfo is { } plugin)
            {
                var sign = plugin.ToPlgString();
                // Embedded hosts can bind a MethodInfo directly without installing a desktop plugin.
                if (!embedded || method.Method is null || PluginManager.GetPluginLocalInfoByPlgStr(sign) != null)
                    Add(sign, plugin.PluginBaseInfo.Version);
                if (NeedsMedia(sign, method.MethodId)) result.TryAdd(Media, MediaRange);
            }
            if (method?.Type == ScenarioMethodType.Action && ActionId(node) is { } id &&
                registry?.Find(id) is { } action) AddType(action.GetType());
            foreach (var port in node.Input.Concat(node.Output)) AddType(port.InputObject?.SerializeType);
        }
        return result;
    }

    public static Dictionary<string, string> Resolve(CustomScenario graph)
    {
        var result = Collect(graph);
        foreach (var (name, range) in graph.Dependencies)
            if (result.ContainsKey(name) || !graph.AutoDependencyNames.Contains(name))
                result[name] = range;
        return result;
    }

    internal static byte[] Serialize(CustomScenario graph)
    {
        var result = Check(graph);
        if (!result.IsCompatible) throw new ScenarioCompatibilityException(result);
        var previous = (graph.Dependencies, graph.AutoDependencyNames);
        graph.Dependencies = (Dictionary<string, string>)result.Dependencies;
        graph.AutoDependencyNames = graph.Dependencies.Keys.Where(name =>
            !previous.Dependencies.ContainsKey(name) || previous.AutoDependencyNames.Contains(name)).ToHashSet(StringComparer.Ordinal);
        try { return JsonSerializer.SerializeToUtf8Bytes(graph, ConfigManger.DefaultOptions); }
        finally { (graph.Dependencies, graph.AutoDependencyNames) = previous; }
    }

    // Inspect the signed declarations before converters try to bind the first missing plugin.
    internal static ScenarioCompatibility Inspect(JsonObject root)
    {
        var requirements = root.TryGetPropertyValue(nameof(CustomScenario.Dependencies), out var declared)
            ? declared?.Deserialize<Dictionary<string, string>>(ConfigManger.DefaultOptions) ?? throw new JsonException("Dependencies")
            : new Dictionary<string, string>(StringComparer.Ordinal);
        requirements.TryAdd(Host, AnyVersion);
        var requiresMedia = false;
        var nodes = root["Nodes"];
        if (nodes is JsonObject wrapper) nodes = wrapper["$values"];
        if (nodes is JsonArray items)
            foreach (var node in items)
            {
                if (node?["ScenarioMethod"] is not JsonObject method ||
                    method["PluginInfo"]?["PluginBaseInfo"]?["NameSign"]?.GetValue<string>() is not { } sign) continue;
                requirements.TryAdd(sign, AnyVersion);
                requiresMedia |= NeedsMedia(sign, method["MethodId"]?.GetValue<string>());
            }
        if (requiresMedia) requirements.TryAdd(Media, MediaRange);
        return new(requirements, CheckVersions(requirements, requiresMedia));
    }

    public static ScenarioCompatibility Check(CustomScenario graph)
    {
        var requirements = Resolve(graph);
        var requiresMedia = graph.Nodes.OfType<ScenarioMethodNode>().Any(node =>
            node.ScenarioMethod?.PluginInfo is { } plugin && NeedsMedia(plugin.ToPlgString(), node.ScenarioMethod.MethodId));
        var issues = CheckVersions(requirements, requiresMedia);
        var registry = ServiceManager.Services?.GetService<IActionRegistry>();
        var integration = ServiceManager.Services?.GetService<ICustomScenarioPluginIntegration>();
        foreach (var node in graph.Nodes.OfType<ScenarioMethodNode>())
        {
            var method = node.ScenarioMethod;
            if (method?.Type == ScenarioMethodType.Action && ActionId(node) is { } id &&
                registry?.Find(id)?.Definition.Surfaces.HasFlag(ActionSurface.Scenario) != true)
                issues.Add(new("ACTION_UNAVAILABLE", id, Lang.Format("lang.kitopia.scenarios.action_unavailable", id)));
            if (method?.PluginInfo is not { } plugin || integration is null) continue;
            var sign = plugin.ToPlgString();
            if (issues.Any(issue => issue.Name == sign)) continue;
            if (method.Method is null || method.ServiceProvider != integration.GetServiceProvider(sign))
                issues.Add(new("STALE_PLUGIN", sign, Lang.Format("lang.kitopia.scenarios.stale_method", sign, method.MethodId)));
        }
        return new(requirements, issues);
    }

    internal static List<ScenarioDependencyIssue> CheckVersions(IReadOnlyDictionary<string, string> requirements,
        bool requiresMedia)
    {
        var issues = new List<ScenarioDependencyIssue>();
        foreach (var (name, range) in requirements)
        {
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith('$') || name.StartsWith('.') ||
                name.Any(c => char.IsControl(c) || "/\\:*?\"<>|".Contains(c)) || name.Trim() != name ||
                string.IsNullOrWhiteSpace(range) || !VersionRange.TryParse(range, out var parsed))
            {
                issues.Add(new("INVALID_DEPENDENCY", name, Lang.Format("lang.kitopia.scenarios.invalid_dependency", name, range)));
                continue;
            }
            var installed = PluginManager.GetPluginLocalInfoByPlgStr(name);
            var version = name == Host ? ConfigManger.Version.ToString() : installed?.PluginBaseInfo.Version;
            if (name == Host)
            {
                if (!PluginDependencyService.VersionInRange(version!, range))
                    issues.Add(new("HOST_INCOMPATIBLE", name, Lang.Format("lang.kitopia.scenarios.host_range", version, range)));
                continue;
            }
            var additional = name == Media && requiresMedia && range != MediaRange ? MediaRange : null;
            if (additional != null && (!VersionRange.TryParse(additional, out var required) ||
                VersionRange.CommonSubSet([parsed, required]).Equals(VersionRange.None)))
            {
                issues.Add(new("HOST_INCOMPATIBLE", name, $"{name} {range}: " +
                    Lang.Format("lang.kitopia.scenarios.media_range", additional)));
                continue;
            }
            var enabled = PluginManager.GetPluginLocalInfoOnlyOnEnableByPlgStr(name);
            var code = installed is null ? "MISSING" :
                !installed.IsPlatformCompatible || !PluginDependencyService.VersionInRange(version!, range) ||
                additional != null && !PluginDependencyService.VersionInRange(version!, additional) ? "INCOMPATIBLE" :
                enabled is null ? "DISABLED" :
                name == Media && PluginManager.GetServiceProvider(name).GetService<Ffmpeg>() is not { HasRequiredFiles: true }
                    ? "INCOMPLETE" : null;
            if (code is null) continue;
            if (name == Extensions && code != "DISABLED")
            {
                issues.Add(new("HOST_INCOMPATIBLE", name, Lang.Format("lang.kitopia.scenarios.bundled_extension", version ?? "-", range)));
                continue;
            }
            var label = code switch
            {
                "MISSING" => "lang.kitopia.plugins.dependency_missing",
                "INCOMPATIBLE" => "lang.kitopia.plugins.dependency_incompatible",
                "INCOMPLETE" => "lang.kitopia.plugins.dependency_incomplete",
                _ => "lang.kitopia.disabled"
            };
            var message = $"{name} {range} ({version ?? "-"}): {Lang.Get(label)}";
            if (additional != null) message += " " + Lang.Format("lang.kitopia.scenarios.media_range", additional);
            issues.Add(new(code, name, message, true, additional));
        }
        return issues;
    }
}
