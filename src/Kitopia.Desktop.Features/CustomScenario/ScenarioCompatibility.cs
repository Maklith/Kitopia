using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Features.CustomScenario;

public sealed record ScenarioCompatibility(IReadOnlyDictionary<string, string> Dependencies,
    IReadOnlyList<ScenarioDependencyIssue> Issues)
{
    public Dictionary<string, string[]>? RequiredNodes { get; init; }
    internal (string Name, string Range)? AdditionalRequirement { get; init; }
    internal ScenarioDependencyReport.Usage? Usage { get; init; }
    internal int? Format { get; init; }
    internal string? Runtime { get; init; }
    internal ScenarioOrigin? Origin { get; init; }
    public bool IsCompatible => Issues.Count == 0;
    public string Message => string.Join(Environment.NewLine, Issues.Select(issue => issue.Message));
    public bool CanRepair => Issues.Any(issue => issue.Repairable) &&
        !Issues.Any(issue => issue.Code is "INVALID_DEPENDENCY" or "HOST_INCOMPATIBLE" or
            "FORMAT_INCOMPATIBLE" or "RUNTIME_INCOMPATIBLE");

    public Task<bool> RepairAsync(CancellationToken cancellationToken = default) =>
        CanRepair && !cancellationToken.IsCancellationRequested
            ? PluginManager.RepairScenarioAsync(new ScenarioRepair(this), cancellationToken)
            : Task.FromResult(false);
}

// One operation owns the staged releases, their catalogue evidence and the confirmation.
internal sealed class ScenarioRepair(ScenarioCompatibility scenario)
{
    private readonly Dictionary<string, IReadOnlyList<VersionDetail>> _catalogues = [];
    private readonly HashSet<string> _replace = scenario.Issues
        .Where(issue => issue.Code is "INCOMPLETE" or "NODE_MISSING").Select(issue => issue.Name).ToHashSet();
    internal ScenarioCompatibility Scenario => scenario;
    internal bool Applying { get; set; }

    // A transitive dependency may be visited before the scenario's direct requirement.
    internal Dictionary<string, string> InitialRanges(string sign)
    {
        var ranges = new Dictionary<string, string>();
        if (scenario.Dependencies.TryGetValue(sign, out var direct)) ranges[string.Empty] = direct;
        if (scenario.AdditionalRequirement is { } service && service.Name == sign)
            ranges["Kitopia"] = service.Range;
        return ranges;
    }

    internal void ValidateApplied()
    {
        var issues = ScenarioDependencies.CheckVersions(scenario.Dependencies, scenario.AdditionalRequirement);
        if (issues.Count != 0) throw new ScenarioCompatibilityException(scenario with { Issues = issues });
        if (scenario.RequiredNodes is null) return;
        foreach (var (provider, ids) in scenario.RequiredNodes)
            if (ScenarioDependencies.MissingMethods(provider, ids) is { Length: > 0 } missing)
                throw new InvalidOperationException(Lang.Format("lang.kitopia.scenarios.missing_nodes",
                    provider, string.Join(", ", missing)));
    }

    internal async Task<IReadOnlyList<VersionDetail>> GetReleasesAsync(string sign, CancellationToken cancellationToken)
    {
        if (!_catalogues.TryGetValue(sign, out var releases))
        {
            releases = await PluginNetworkService.GetAvailableVersionsAsync(sign, cancellationToken) ?? [];
            cancellationToken.ThrowIfCancellationRequested();
            _catalogues.Add(sign, releases);
        }
        return releases;
    }

    internal async Task<bool> NeedsReplacementAsync(string sign, IReadOnlyCollection<string> ranges,
        CancellationToken cancellationToken)
    {
        if (_replace.Contains(sign)) return true;
        if (scenario.RequiredNodes?.GetValueOrDefault(sign) is not { Length: > 0 } ids ||
            PluginManager.GetPluginLocalInfoByPlgStr(sign) is not { IsCompatible: true } local) return false;
        if (PluginManager.GetEnablePlugins().ContainsKey(sign))
            return ScenarioDependencies.MissingMethods(sign, ids).Length != 0;
        // Never load a disabled plugin just to inspect its methods.
        if (PluginReleaseRules.IsHostBundled(sign)) return false;
        var releases = await GetReleasesAsync(sign, cancellationToken);
        var version = local.PluginBaseInfo.Version;
        return SelectVersion(sign, releases, ranges, version) != version;
    }

    internal string? SelectVersion(string sign, IReadOnlyList<VersionDetail> releases,
        IReadOnlyCollection<string> ranges, string? disabledVersion = null)
    {
        var nodes = scenario.RequiredNodes?.GetValueOrDefault(sign);
        var available = releases.Where(item => item.CanInstallOnCurrentPlatform &&
            (item.CompatibilityByPlatform is null || item.CurrentPlatformCompatibility?.SupportsHost == true));
        if (nodes is not { Length: > 0 })
            return PluginDependencyService.SelectDependencyVersion(available.Select(item => item.Version), ranges);

        bool Matches(string[] catalog) => nodes.All(id => catalog.Contains(id, StringComparer.Ordinal));
        var local = disabledVersion is not null && ranges.All(range =>
            PluginDependencyService.VersionInRange(disabledVersion, range)) ? disabledVersion : null;
        if (local is not null && releases.FirstOrDefault(item => item.Version == local)
                ?.CurrentPlatformCompatibility?.ScenarioNodes is { } localNodes)
        {
            if (Matches(localNodes)) return local;
            local = null;
        }
        var declared = PluginDependencyService.SelectDependencyVersion(available.Where(item =>
            item.CurrentPlatformCompatibility?.ScenarioNodes is { } catalog && Matches(catalog))
            .Select(item => item.Version), ranges);
        if (declared is not null || local is not null) return declared ?? local;
        // A missing catalogue can only be tried with an explicit warning. An empty one is a mismatch.
        return PluginDependencyService.SelectDependencyVersion(available.Where(item =>
            item.CurrentPlatformCompatibility?.ScenarioNodes is null).Select(item => item.Version), ranges);
    }

    internal Dictionary<string, string> DescribeChanges(IEnumerable<PluginLocalInfo> order,
        IReadOnlyList<PluginLocalInfo> installed, IReadOnlySet<string> running, IReadOnlySet<string> desired,
        IReadOnlySet<PluginLocalInfo> stopped, IReadOnlySet<string> closure)
    {
        var changes = new Dictionary<string, string>();
        foreach (var target in order)
        {
            var sign = target.ToPlgString();
            var current = installed.FirstOrDefault(item => item.ToPlgString() == sign);
            var replace = !ReferenceEquals(current, target);
            var enable = !running.Contains(sign) || !desired.Contains(sign) && closure.Contains(sign);
            var reload = current is not null && stopped.Contains(current);
            if (!replace && !enable && !reload) continue;

            var version = target.PluginBaseInfo.Version;
            var actions = new List<string>();
            if (replace)
            {
                var previous = current?.PluginBaseInfo.Version;
                actions.Add(Lang.Get(previous is null ? "lang.kitopia.install" :
                    PluginDependencyService.IsVersionNewer(version, previous) ? "lang.kitopia.scenarios.repair_upgrade" :
                    PluginDependencyService.IsVersionNewer(previous, version) ? "lang.kitopia.scenarios.repair_downgrade" :
                    "lang.kitopia.plugins.reinstall_dependency"));
                if (previous is not null) version = $"{previous} → {version}";
            }
            if (enable) actions.Add(Lang.Get("lang.kitopia.enable"));
            if (reload) actions.Add(Lang.Get("lang.kitopia.scenarios.repair_reload"));
            var line = $"{sign} {version}: {string.Join(" + ", actions)}";
            if (!scenario.Dependencies.ContainsKey(sign))
                line += " · " + Lang.Get("lang.kitopia.scenarios.repair_indirect");
            if (scenario.RequiredNodes?.GetValueOrDefault(sign) is { Length: > 0 } ids &&
                (replace || !running.Contains(sign)) &&
                _catalogues.GetValueOrDefault(sign)?.FirstOrDefault(item => item.Version == target.PluginBaseInfo.Version)
                    ?.CurrentPlatformCompatibility?.ScenarioNodes is null)
                line += "\n  " + Lang.Format("lang.kitopia.scenarios.repair_unknown_nodes", string.Join(", ", ids));
            changes.Add(sign, line);
        }
        return changes;
    }

    internal static IEnumerable<(string Id, string Detail)> AffectedScenarios(IEnumerable<CustomScenario> scenarios,
        IReadOnlyDictionary<string, string> changes)
    {
        foreach (var graph in scenarios)
        {
            var requirements = graph.OfflineDocument is { } document
                ? ScenarioDependencies.Inspect(document).Dependencies : ScenarioDependencies.Resolve(graph);
            var affected = changes.Keys.Where(sign => requirements.ContainsKey(sign) ||
                    !graph.IsOffline && graph.IsUseThePlugin(sign))
                // Consent is rechecked against this text. Preserve exact constraints and distinguish
                // presence from a plugin reference without any declaration.
                .Select(sign => !requirements.TryGetValue(sign, out var range) ? sign :
                    range == ScenarioDependencies.AnyVersion ? $"{sign} ({Lang.Get("lang.kitopia.requirements.presence")})" :
                    $"{sign} {range}").ToArray();
            if (affected.Length != 0)
                yield return (graph.Uuid, $"{graph.Name} ({string.Join(", ", affected)})");
        }
    }

    internal static async Task<bool> ConfirmAsync(IReadOnlyDictionary<string, string> changes,
        CancellationToken cancellationToken)
    {
        var services = ServiceManager.Services;
        if (services?.GetService<IPromptService>() is not { } prompt) return false;
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow
            ?? services.GetService<IWindowTool>()?.GetForegroundWindow();
        if (owner is null || ((!owner.IsVisible || owner.WindowState == WindowState.Minimized) &&
            services.GetService<INavigationService>()?.Open("window/main").Success != true)) return false;

        var affected = AffectedScenarios(CustomScenarioManger.CustomScenarios, changes).ToArray();
        var body = string.Join("\n", changes.Values);
        if (affected.Length > 0)
            body += "\n\n" + Lang.Format("lang.kitopia.scenarios.repair_affected",
                string.Join("\n", affected.Select(item => item.Detail)));
        if (!await prompt.ConfirmAsync(owner, new ConfirmationRequest
            {
                Title = Lang.Get("lang.kitopia.scenarios.repair_title"),
                Body = body,
                ConfirmLabel = Lang.Get("lang.kitopia.scenarios.repair_apply"),
                CancelLabel = Lang.Get("lang.kitopia.cancel")
            }, cancellationToken) || cancellationToken.IsCancellationRequested || !owner.IsVisible) return false;
        if (!affected.SequenceEqual(AffectedScenarios(CustomScenarioManger.CustomScenarios, changes)))
            throw new InvalidOperationException(Lang.Get("lang.kitopia.scenarios.repair_changed"));
        return true;
    }
}

public sealed record ScenarioDependencyIssue(string Code, string Name, string Message, bool Repairable = false,
    string? AdditionalRange = null)
{
    internal bool MissingNodes { get; init; }
}

public sealed class ScenarioCompatibilityException(ScenarioCompatibility compatibility)
    : InvalidOperationException(compatibility.Message)
{
    public ScenarioCompatibility Compatibility { get; } = compatibility;
}
