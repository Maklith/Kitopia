using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Feature.Localization;
using NuGet.Versioning;

namespace Kitopia.Desktop.Features.CustomScenario;

// A display snapshot, never a source of installation, binding or serialization decisions.
public sealed class ScenarioDependencyReport
{
    public sealed record Group(string Provider, string Name, string Status, string Summary, string Details, bool HasIssue);

    internal sealed class Usage
    {
        internal readonly Dictionary<string, Dictionary<(bool IsAction, string Id), string>> Nodes = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, HashSet<string>> Reasons = new(StringComparer.Ordinal);

        internal void Node(string sign, ScenarioMethodNode node, string? actionId = null)
        {
            if (!Nodes.TryGetValue(sign, out var nodes)) Nodes[sign] = nodes = [];
            // Generic and dedicated action nodes can have different titles for the same ID.
            var label = actionId == null ? NodeTitle(node) : NodeLabel(node.Title, actionId);
            var id = actionId ?? node.ScenarioMethod?.MethodId;
            nodes.TryAdd((actionId != null, string.IsNullOrEmpty(id) ? label : id), label);
        }

        internal void Reason(string? sign, string key, string? value = null)
        {
            if (string.IsNullOrEmpty(sign)) return;
            if (!Reasons.TryGetValue(sign, out var reasons)) Reasons[sign] = reasons = [];
            reasons.Add(value == null ? Lang.Get(key) : Lang.Format(key, value));
        }
    }

    internal static string NodeTitle(ScenarioMethodNode node)
    {
        var id = node.ScenarioMethod?.MethodId ?? ScenarioNodePresentation.Key(node);
        var name = node.ScenarioMethod?.Attribute?.Name ?? node.Title;
        return NodeLabel(name, id);
    }

    private static string NodeLabel(string? name, string id)
    {
        if (string.IsNullOrWhiteSpace(name)) return id;
        var title = Lang.Get(name);
        return string.IsNullOrEmpty(id) || title == id ? title : $"{title} · {id}";
    }

    internal static string? FormatRange(string? range)
    {
        if (range is null or ScenarioDependencies.AnyVersion) return null;
        if (!VersionRange.TryParse(range, out var parsed) || parsed.IsFloating) return range;
        if (parsed.MinVersion != null && parsed.MinVersion == parsed.MaxVersion && parsed.IsMinInclusive && parsed.IsMaxInclusive)
            return $"= {parsed.MinVersion}";
        var min = parsed.MinVersion == null ? null : $"{(parsed.IsMinInclusive ? "≥" : "> ")}{parsed.MinVersion}";
        var max = parsed.MaxVersion == null ? null : $"{(parsed.IsMaxInclusive ? "≤" : "< ")}{parsed.MaxVersion}";
        return min == null ? max : max == null ? min : $"{min}, {max}";
    }

    internal static string DescribeProvider(string sign, string range) =>
        FormatRange(range) is { } text ? $"{sign} {text}" : sign;

    internal IReadOnlyDictionary<string, string> Requirements { get; }
    public List<Group> Groups { get; } = [];
    public string Status { get; }
    public string? Technical { get; }
    public string? Problems { get; }
    public string? Solution { get; }
    public string Details => string.Join(Environment.NewLine,
        Groups.Select(group => $"{group.Name} · {group.Status}\n{group.Summary}\n{group.Details}")
            .Append(Problems).Append(Technical).Where(line => !string.IsNullOrEmpty(line)));

    internal ScenarioDependencyReport(ScenarioCompatibility result, string? status = null, bool provisional = false)
    {
        var usage = result.Usage;
        var format = result.Format;
        var origin = result.Origin;
        Requirements = result.Dependencies;
        Status = status ?? (result.IsCompatible ? Lang.Get("lang.kitopia.requirements.met") :
            Lang.Format("lang.kitopia.requirements.issues", result.Issues.Count));
        if (result.Issues.Any(issue => issue.Code is "MISSING" or "DISABLED" or "INCOMPLETE" or "INCOMPATIBLE"))
            Solution = Lang.Get("lang.kitopia.requirements.plugin_help");
        var metadata = new List<string>();
        if (format is > 0) metadata.Add(Lang.Format("lang.kitopia.scenarios.format_version", $"v{format}"));
        if (format == 2 && FormatRange(result.Runtime) is { Length: > 0 } runtime)
            metadata.Add(Lang.Format("lang.kitopia.scenarios.runtime_version", runtime));
        if (origin != null) metadata.Add(Lang.Format("lang.kitopia.requirements.origin", origin.ProductVersion, origin.SdkVersion));
        if (metadata.Count != 0) Technical = string.Join(Environment.NewLine, metadata);

        var providers = new HashSet<string>(Requirements.Keys, StringComparer.Ordinal);
        if (usage != null) providers.UnionWith(usage.Nodes.Keys);
        if (result.RequiredNodes != null) providers.UnionWith(result.RequiredNodes.Keys);
        if (result.AdditionalRequirement is { } service) providers.Add(service.Name);
        foreach (var sign in providers)
        {
            var installed = PluginManager.GetPluginLocalInfoByPlgStr(sign)?.PluginBaseInfo;
            var name = installed?.Name is { Length: > 0 } local ? local : sign switch
            {
                PluginReleaseRules.HostBundledPluginNameSign => "KitopiaEx",
                PluginReleaseRules.HostBundledFfmpegPluginNameSign => "FFmpeg",
                _ => sign
            };
            var issues = result.Issues.Where(issue => issue.Name == sign).ToArray();
            var state = issues.FirstOrDefault()?.Code switch
            {
                "MISSING" => "lang.kitopia.plugins.dependency_missing",
                "DISABLED" => "lang.kitopia.disabled",
                "INCOMPLETE" => "lang.kitopia.plugins.dependency_incomplete",
                "NODE_MISSING" => "lang.kitopia.requirements.missing_nodes",
                "HOST_INCOMPATIBLE" when issues[0].MissingNodes => "lang.kitopia.requirements.missing_nodes",
                "STALE_PLUGIN" or "BINDING_FAILED" => "lang.kitopia.requirements.binding",
                not null => "lang.kitopia.scenario_compatibility_incompatible",
                null when provisional => "lang.kitopia.requirements.pending",
                null when sign == "Kitopia" => "lang.kitopia.requirements.builtin",
                null when sign == PluginReleaseRules.HostBundledFfmpegPluginNameSign => "lang.kitopia.plugins.dependency_ready",
                _ => "lang.kitopia.enabled"
            };
            IReadOnlyCollection<string>? nodes = usage?.Nodes.GetValueOrDefault(sign)?.Values;
            if (result.RequiredNodes?.GetValueOrDefault(sign) is { Length: > 0 } ids)
                nodes = ScenarioDependencies.ResolveMethods(sign, ids.Distinct(StringComparer.Ordinal))
                    .Select(item => NodeLabel(item.Method?.Attribute?.Name, item.Id)).ToArray();
            var reasons = usage?.Reasons.GetValueOrDefault(sign);
            var summary = nodes is { Count: > 0 } ? Lang.Format("lang.kitopia.requirements.nodes", nodes.Count) :
                reasons?.FirstOrDefault() ?? Lang.Get(sign == "Kitopia" ? "lang.kitopia.requirements.legacy" : "lang.kitopia.requirements.declared");
            var lines = new List<string>();
            if (nodes != null) lines.AddRange(nodes);
            if (reasons != null) lines.AddRange(reasons.Where(reason => reason != summary));
            if (FormatRange(Requirements.GetValueOrDefault(sign)) is { Length: > 0 } range)
                lines.Add(Lang.Format("lang.kitopia.requirements.range", range));
            if (result.AdditionalRequirement is { } extra && extra.Name == sign && extra.Range != Requirements.GetValueOrDefault(sign))
                lines.Add(Lang.Format("lang.kitopia.scenarios.media_range", FormatRange(extra.Range)));
            if (installed?.Version is { Length: > 0 } version) lines.Add(Lang.Format("lang.kitopia.requirements.installed", version));
            if (name != sign || lines.Count == 0 && issues.Length == 0) lines.Add(sign);
            lines.AddRange(issues.Select(issue => issue.Message));
            Groups.Add(new(sign, name, Lang.Get(state), summary, string.Join(Environment.NewLine, lines), issues.Length != 0));
        }
        var general = result.Issues.Where(issue => !providers.Contains(issue.Name)).Select(issue => issue.Message);
        var problems = string.Join(Environment.NewLine, general);
        Problems = problems.Length > 0 ? problems : null;
    }
}
