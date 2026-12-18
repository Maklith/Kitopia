using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Feature.Localization;

namespace Kitopia.Desktop.Features.CustomScenario;

public sealed record ScenarioCompatibility(IReadOnlyDictionary<string, string> Dependencies,
    IReadOnlyList<ScenarioDependencyIssue> Issues)
{
    public bool IsCompatible => Issues.Count == 0;
    public string Message => string.Join(Environment.NewLine, Issues.Select(issue => issue.Message));
    public bool CanRepair => Issues.Any(issue => issue.Repairable) &&
        !Issues.Any(issue => issue.Code is "INVALID_DEPENDENCY" or "HOST_INCOMPATIBLE");

    public async Task RepairAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRepair) return;
        var failed = new List<string>();
        foreach (var issue in Issues.Where(item => item.Repairable))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var range = Dependencies[issue.Name];
            var success = await PluginManager.InstallDependencyAsync(issue.Name, range,
                reinstall: issue.Code == "INCOMPLETE", cancellationToken: cancellationToken,
                additionalRange: issue.AdditionalRange);
            cancellationToken.ThrowIfCancellationRequested();
            if (!success) failed.Add($"{issue.Name} {range}");
        }
        if (failed.Count > 0)
            throw new InvalidOperationException(Lang.Get("lang.kitopia.plugin_installation_failed") + ": " +
                string.Join(", ", failed));
    }
}

public sealed record ScenarioDependencyIssue(string Code, string Name, string Message, bool Repairable = false,
    string? AdditionalRange = null);

public sealed class ScenarioCompatibilityException(ScenarioCompatibility compatibility)
    : InvalidOperationException(compatibility.Message)
{
    public ScenarioCompatibility Compatibility { get; } = compatibility;
}
