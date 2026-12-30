using System.Reflection;
using PluginCore.CustomScenario.Attribute.Scenario;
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

internal sealed record ScenarioOrigin(string ProductVersion, string SdkVersion);

public static class ScenarioDependencies
{
    // The file format also versions incompatible changes in execution semantics.
    internal const int CurrentFormat = 3;
    private const string LegacyV2Runtime = "1.0.0";
    private const string Guard = "[0.0.0]";
    private const string Host = "Kitopia";
    private const string Extensions = PluginReleaseRules.HostBundledPluginNameSign;
    private const string Media = PluginReleaseRules.HostBundledFfmpegPluginNameSign;
    internal const string AnyVersion = "[0.0.0-0,)";

    private static string? ActionId(ScenarioMethodNode node) =>
        node.ScenarioMethod?.ValueName is { Length: > 0 } name ? name :
        node.Input.Count > 1 && !node.Input[1].IsConnected ? node.Input[1].InputObject.Value as string : null;

    internal static (string Name, string Range) LegacyMediaRequirement =>
        (Media, PluginManager.GetPluginLocalInfoByPlgStr(Extensions)?.PluginBaseInfo.OptionalDependencies?
            .GetValueOrDefault(Media) ?? "[1.0.0,2.0.0)");

    private static bool NeedsMedia(string sign, string? id) =>
        sign == Extensions && id?.StartsWith("ffmpeg.", StringComparison.Ordinal) == true;

    private static string Intersect(string left, string right)
    {
        if (left == right || right == AnyVersion) return left;
        if (left == AnyVersion) return right;
        if (!VersionRange.TryParse(left, out var a) || !VersionRange.TryParse(right, out var b)) return "";
        var common = VersionRange.CommonSubSet([a, b]);
        if (common.Equals(VersionRange.None)) return "";
        // CommonSubSet intersects the interval but drops the floating filter. NuGet
        // writes that filter in place of the lower bound, so never erase a tighter floor.
        var filter = a.Float ?? b.Float;
        if (filter is null) return common.ToNormalizedString();
        if (common.MinVersion == common.MaxVersion)
            return a.Float?.Satisfies(common.MinVersion!) != false && b.Float?.Satisfies(common.MinVersion!) != false
                ? common.ToNormalizedString() : "";
        if (common.MinVersion != filter.MinVersion || a.IsFloating && b.IsFloating && !filter.Equals(b.Float))
            return "";
        return new VersionRange(common, filter).ToNormalizedString();
    }

    public static Dictionary<string, string> Collect(CustomScenario graph, IEnumerable<CustomScenarioValue>? inputs = null,
        IEnumerable<string>? triggers = null) => Collect(graph, inputs, triggers, null);

    // Record provenance only for a visible report, alongside the actual dependency walk.
    private static Dictionary<string, string> Collect(CustomScenario graph, IEnumerable<CustomScenarioValue>? inputs,
        IEnumerable<string>? triggers, ScenarioDependencyReport.Usage? usage)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var manager = ServiceManager.Services?.GetService<IPluginManger>();
        var embedded = ServiceManager.Services?.GetService<ICustomScenarioPluginIntegration>() is null;
        var registry = ServiceManager.Services?.GetService<IActionRegistry>();
        void Add(string? sign, string range = AnyVersion)
        {
            if (string.IsNullOrEmpty(sign)) return;
            result[sign] = result.TryGetValue(sign, out var current) ? Intersect(current, range) : range;
        }
        void AddType(Type? type, (ScenarioMethodNode Node, string Id)? action = null)
        {
            if (type is null) return;
            var sign = manager?.GetPluginInfo(type)?.NameSign;
            if (sign != null) Add(sign);
            if (action is { } source) usage?.Node(sign ?? Host, source.Node, source.Id);
            else if (sign != null) usage?.Reason(sign, "lang.kitopia.requirements.type", type.Name);
            if (manager == null) return;
            if (type.HasElementType) AddType(type.GetElementType());
            foreach (var argument in type.GenericTypeArguments) AddType(argument);
        }

        foreach (var trigger in triggers ?? graph.AutoTriggers)
            if (CustomScenarioGlobe.Triggers.TryGetValue(trigger, out var info) && !embedded)
            {
                Add(info.PluginInfo);
                usage?.Reason(info.PluginInfo, "lang.kitopia.requirements.trigger", Lang.Get(info.Name ?? trigger));
            }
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
                {
                    Add(sign);
                    usage?.Node(sign, node);
                }
            }
            else if (method is { Type: ScenarioMethodType.PluginMethod }) usage?.Node(Host, node);
            if (method?.Method is { DeclaringType: { } owner } bound)
            {
                foreach (var requirement in owner.GetCustomAttributes<RequiresPluginAttribute>()
                             .Concat(bound.GetCustomAttributes<RequiresPluginAttribute>()))
                {
                    // Never take service constraints from PluginInfo embedded in a downloaded graph.
                    var provider = manager?.GetPluginInfo(owner) ?? (embedded ? method.PluginInfo?.PluginBaseInfo : null);
                    var service = requirement.NameSign;
                    var declared = provider?.OptionalDependencies?.GetValueOrDefault(service) ??
                        provider?.Dependencies?.GetValueOrDefault(service);
                    var range = requirement.VersionRange;
                    Add(service, declared is null ? range ?? "" : range is null ? declared : Intersect(declared, range));
                    usage?.Reason(service, "lang.kitopia.requirements.service", ScenarioDependencyReport.NodeTitle(node));
                }
            }
            if (method?.Type == ScenarioMethodType.Action && ActionId(node) is { } id &&
                registry?.Find(id) is { } action) AddType(ActionRegistry.ImplementationType(action), (node, id));
            foreach (var port in node.Input.Concat(node.Output)) AddType(port.InputObject?.SerializeType);
        }
        return result;
    }

    public static Dictionary<string, string> Resolve(CustomScenario graph, IEnumerable<CustomScenarioValue>? inputs = null,
        IEnumerable<string>? triggers = null) => Resolve(graph, inputs, triggers, null);

    private static Dictionary<string, string> Resolve(CustomScenario graph, IEnumerable<CustomScenarioValue>? inputs,
        IEnumerable<string>? triggers, ScenarioDependencyReport.Usage? usage)
    {
        var result = Collect(graph, inputs, triggers, usage);
        foreach (var (name, range) in graph.Dependencies)
        {
            if (name != Host && graph.AutoDependencyNames.Contains(name)) continue;
            result[name] = result.TryGetValue(name, out var inferred) ? Intersect(range, inferred) : range;
            usage?.Reason(name, name == Host ? "lang.kitopia.requirements.legacy" : "lang.kitopia.requirements.manual");
        }
        return result;
    }

    // Dependencies holds the effective range for preflight. Preserve the original declaration only
    // where a service tightened it, so deleting the service node can also relax a manual overlap.
    internal static void RestoreExplicitRanges(CustomScenario graph, JsonObject root)
    {
        if (root["ExplicitDependencyRanges"] is not { } ranges) return;
        foreach (var (name, range) in ranges.AsObject())
        {
            if (name == Host || graph.AutoDependencyNames.Contains(name) ||
                !graph.Dependencies.TryGetValue(name, out var effective) ||
                range?.GetValue<string>() is not { } declared || !VersionRange.TryParse(declared, out _) ||
                Intersect(declared, effective) != Intersect(effective, effective))
                throw new JsonException($"ExplicitDependencyRanges: {name}");
            graph.Dependencies[name] = declared;
        }
    }

    internal static byte[] Serialize(CustomScenario graph)
    {
        var result = Check(graph);
        if (!result.IsCompatible) throw new ScenarioCompatibilityException(result);
        // Project wire-only metadata onto the serialized graph, not the running instance.
        var root = JsonSerializer.SerializeToNode(graph, ConfigManger.DefaultOptions)!.AsObject();
        root["FormatVersion"] = CurrentFormat;
        root["CreatedWith"] = JsonSerializer.SerializeToNode(graph.CreatedWith ??
            new ScenarioOrigin(ConfigManger.Version.ToFullString(), ServiceManager.SdkVersion));
        if (result.Dependencies.TryGetValue(Host, out var legacy)) root["LegacyProductVersion"] = legacy;
        var dependencies = new JsonObject { [Host] = Guard };
        var automatic = new JsonArray();
        var explicitRanges = new JsonObject();
        foreach (var (name, range) in result.Dependencies)
        {
            if (name == Host) continue;
            dependencies[name] = range;
            if (!graph.Dependencies.TryGetValue(name, out var declared) || graph.AutoDependencyNames.Contains(name))
                automatic.Add(name);
            else if (declared != range) explicitRanges[name] = declared;
        }
        if (explicitRanges.Count > 0) root["ExplicitDependencyRanges"] = explicitRanges;
        root[nameof(graph.Dependencies)] = dependencies;
        root[nameof(graph.AutoDependencyNames)] = automatic;
        return JsonSerializer.SerializeToUtf8Bytes(root, ConfigManger.DefaultOptions);
    }

    // Inspect the signed declarations before converters try to bind the first missing plugin.
    internal static ScenarioCompatibility Inspect(JsonObject root)
    {
        var requirements = root.TryGetPropertyValue(nameof(CustomScenario.Dependencies), out var declared)
            ? declared?.Deserialize<Dictionary<string, string>>(ConfigManger.DefaultOptions) ?? throw new JsonException("Dependencies")
            : new Dictionary<string, string>(StringComparer.Ordinal);
        var format = root.ContainsKey("FormatVersion") ? root["FormatVersion"]?.GetValue<int>() ?? 0 : 1;
        var runtime = format == CurrentFormat && root.ContainsKey("RuntimeVersion")
            ? string.Empty : root["RuntimeVersion"]?.GetValue<string>();
        if (format is 2 or CurrentFormat)
        {
            if (!requirements.Remove(Host, out var guard) || guard != Guard) format = 0;
            if (root.ContainsKey("LegacyProductVersion")) requirements[Host] = root["LegacyProductVersion"]?.GetValue<string>() ?? "";
        }
        else if (root.ContainsKey("LegacyProductVersion")) format = 0;
        var requiresMedia = false;
        var requiredNodes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var nodes = root["Nodes"];
        if (nodes is JsonObject wrapper) nodes = wrapper["$values"];
        if (nodes is JsonArray items)
            foreach (var node in items)
            {
                if (node?["ScenarioMethod"] is not JsonObject method) continue;
                var sign = method["PluginInfo"]?["PluginBaseInfo"]?["NameSign"]?.GetValue<string>();
                if (sign is not null) requirements.TryAdd(sign, AnyVersion);
                else if (method["Type"]?.GetValue<int>() != (int)ScenarioMethodType.PluginMethod) continue;
                var id = method["MethodId"]?.GetValue<string>() ?? method["Attribute"]?["Id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id)) continue; // Pre-ID files bind via their legacy signature.
                sign ??= Host;
                if (!requiredNodes.TryGetValue(sign, out var ids)) requiredNodes.Add(sign, ids = []);
                ids.Add(id);
                if (format == 1) requiresMedia |= NeedsMedia(sign, id);
            }
        // Keep the v1 service constraint even when the installed version already satisfies it.
        (string Name, string Range)? additional = requiresMedia ? LegacyMediaRequirement : null;
        if (additional is { } service && requirements.TryAdd(service.Name, service.Range)) additional = null;
        var issues = CheckVersions(requirements, additional, format, runtime);
        foreach (var (sign, ids) in requiredNodes) CheckMethods(issues, sign, ids);
        return new(requirements, issues)
        {
            AdditionalRequirement = additional, Format = format, Runtime = runtime,
            Origin = root["CreatedWith"] is JsonObject origin &&
                origin["ProductVersion"] is JsonValue product && product.TryGetValue<string>(out var productVersion) &&
                origin["SdkVersion"] is JsonValue sdk && sdk.TryGetValue<string>(out var sdkVersion)
                ? new(productVersion, sdkVersion) : null,
            RequiredNodes = requiredNodes.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal)
        };
    }

    internal static void CheckMethods(List<ScenarioDependencyIssue> issues, string sign, IEnumerable<string> ids)
    {
        if (issues.Any(issue => issue.Name == sign)) return;
        var missing = MissingMethods(sign, ids);
        if (missing.Length == 0) return;
        var bundled = sign is Host or Extensions;
        issues.Add(new(bundled ? "HOST_INCOMPATIBLE" : "NODE_MISSING", sign,
            Lang.Format(bundled ? "lang.kitopia.scenarios.bundled_method" : "lang.kitopia.scenarios.missing_nodes",
                sign, string.Join(", ", missing)), !bundled) { MissingNodes = true });
    }

    // Enumerate local metadata only. Never load a provider to display or check a catalog.
    internal static IEnumerable<(string Id, ScenarioMethod? Method)> ResolveMethods(string provider, IEnumerable<string> ids)
    {
        IEnumerable<ScenarioMethod> registered = provider == Host
            ? DeviceScenarioNodes.CreateMethods(null).Concat(DeviceScenarioNodes.CreateMethods(null, typeof(HostScenarioNodes)))
            : PluginManager.GetEnablePlugins().TryGetValue(provider, out var plugin)
                ? plugin.RegisteredMethods(ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup) : [];
        var methods = registered.ToArray();
        foreach (var id in ids)
        {
            var matches = methods.Where(method => ScenarioMethod.MatchesId(method.Attribute, id)).Take(2).ToArray();
            yield return (id, matches.Length == 1 && !string.IsNullOrWhiteSpace(id) ? matches[0] : null);
        }
    }

    internal static string[] MissingMethods(string provider, IEnumerable<string> ids) =>
        ResolveMethods(provider, ids).Where(item => item.Method == null).Select(item => item.Id).ToArray();

    public static ScenarioCompatibility Check(CustomScenario graph, IEnumerable<string>? triggers = null)
    {
        // An offline document must be rebound by ReadGraph, even after all providers are installed.
        if (graph.IsOffline)
            return new(graph.Dependencies, [new("OFFLINE_DRAFT", graph.Name, Lang.Get("lang.kitopia.scenarios.offline_help"))]);
        return CheckBindings(graph, Resolve(graph, triggers: triggers));
    }

    internal static ScenarioCompatibility CheckForDisplay(CustomScenario graph, IEnumerable<CustomScenarioValue>? inputs = null,
        IEnumerable<string>? triggers = null)
    {
        if (graph.IsOffline) return Check(graph, triggers);
        var usage = new ScenarioDependencyReport.Usage();
        return CheckBindings(graph, Resolve(graph, inputs, triggers, usage), usage);
    }

    private static ScenarioCompatibility CheckBindings(CustomScenario graph, Dictionary<string, string> requirements,
        ScenarioDependencyReport.Usage? usage = null)
    {
        var issues = CheckVersions(requirements, null, CurrentFormat);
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
        return new(requirements, issues) { Usage = usage, Format = CurrentFormat, Origin = graph.CreatedWith };
    }

    internal static bool IsValidDependencyName(string name) =>
        !string.IsNullOrWhiteSpace(name) && !name.StartsWith('$') && !name.StartsWith('.') &&
        name.Trim() == name && !name.Any(c => char.IsControl(c) || "/\\:*?\"<>|".Contains(c));

    internal static List<ScenarioDependencyIssue> CheckVersions(IReadOnlyDictionary<string, string> requirements,
        (string Name, string Range)? additionalRequirement, int? format = null, string? runtime = null)
    {
        var issues = new List<ScenarioDependencyIssue>();
        if ((format ?? 1) is not (1 or 2 or CurrentFormat) || (format != 2 && runtime is not null))
            issues.Add(new("FORMAT_INCOMPATIBLE", "FormatVersion", Lang.Format("lang.kitopia.scenarios.unsupported_format", format ?? 1)));
        else if (format == 2 && (runtime is null || !PluginDependencyService.VersionInRange(LegacyV2Runtime, runtime)))
            issues.Add(new("RUNTIME_INCOMPATIBLE", "RuntimeVersion", Lang.Format("lang.kitopia.scenarios.runtime_range", LegacyV2Runtime, runtime ?? "-")));
        foreach (var (name, range) in requirements)
        {
            if (!IsValidDependencyName(name) || string.IsNullOrWhiteSpace(range) ||
                !VersionRange.TryParse(range, out var parsed))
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
            var additional = additionalRequirement is { } service && service.Name == name && service.Range != range
                ? service.Range : null;
            if (additional != null && (!VersionRange.TryParse(additional, out var required) ||
                VersionRange.CommonSubSet([parsed, required]).Equals(VersionRange.None)))
            {
                issues.Add(new("HOST_INCOMPATIBLE", name, $"{ScenarioDependencyReport.DescribeProvider(name, range)}: " +
                    Lang.Format("lang.kitopia.scenarios.media_range", ScenarioDependencyReport.FormatRange(additional))));
                continue;
            }
            var enabled = PluginManager.GetPluginLocalInfoOnlyOnEnableByPlgStr(name);
            var code = installed is null ? "MISSING" :
                !installed.IsCompatible || !PluginDependencyService.VersionInRange(version!, range) ||
                additional != null && !PluginDependencyService.VersionInRange(version!, additional) ? "INCOMPATIBLE" :
                enabled is null ? "DISABLED" :
                name == Media && PluginManager.GetServiceProvider(name).GetService<Ffmpeg>() is not { HasRequiredFiles: true }
                    ? "INCOMPLETE" : null;
            if (code is null) continue;
            if (name == Extensions && code != "DISABLED")
            {
                issues.Add(new("HOST_INCOMPATIBLE", name, Lang.Format("lang.kitopia.scenarios.bundled_extension", version ?? "-",
                    ScenarioDependencyReport.FormatRange(range) ?? Lang.Get("lang.kitopia.requirements.presence"))));
                continue;
            }
            var label = code switch
            {
                "MISSING" => "lang.kitopia.plugins.dependency_missing",
                "INCOMPATIBLE" => "lang.kitopia.plugins.dependency_incompatible",
                "INCOMPLETE" => "lang.kitopia.plugins.dependency_incomplete",
                _ => "lang.kitopia.disabled"
            };
            var message = $"{ScenarioDependencyReport.DescribeProvider(name, range)} ({version ?? "-"}): {Lang.Get(label)}";
            if (additional != null) message += " " + Lang.Format("lang.kitopia.scenarios.media_range", ScenarioDependencyReport.FormatRange(additional));
            issues.Add(new(code, name, message, true, additional));
        }
        return issues;
    }
}
