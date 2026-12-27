using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioRepairTests
{
    [TestMethod]
    public async Task SelectVersion_NodeMissing_RequiresAllIdsAndRangesAndPrefersDeclaredToUnknown()
    {
        var repair = new ScenarioRepair(new ScenarioCompatibility(
            new Dictionary<string, string> { ["provider"] = "[1.0.0,)" },
            [new("NODE_MISSING", "provider", "", true)])
        {
            RequiredNodes = new() { ["provider"] = ["alias", "node"] }
        });
        var unknown = Release("1.0.0", null);
        var empty = Release("1.1.0", []);
        var partial = Release("1.2.0", ["Alias", "node"]);
        var declared = Release("1.3.0", ["node", "alias", "other"]);
        var outside = Release("2.0.0", ["node", "alias"]);
        var incompatible = Release("1.4.0", ["node", "alias"]);
        incompatible.CurrentPlatformCompatibility!.SdkVersion = "[9999.0.0]";
        string[] ranges = ["[1.0.0,)", "[1.0.0,2.0.0)"];

        Assert.IsTrue(await repair.NeedsReplacementAsync("provider", ranges, default));
        Assert.AreEqual("1.3.0", repair.SelectVersion("provider", [unknown, empty, partial, declared, outside], ranges));
        Assert.AreEqual("1.0.0", repair.SelectVersion("provider", [unknown, empty, partial, outside], ranges));
        Assert.IsNull(repair.SelectVersion("provider", [empty, partial, outside, incompatible], ranges));
    }

    [TestMethod]
    public void SelectVersion_DisabledProvider_PrefersKnownMatchWithoutReplacingUsableLocalVersion()
    {
        var repair = new ScenarioRepair(new ScenarioCompatibility(new Dictionary<string, string> { ["provider"] = "*" },
            [new("DISABLED", "provider", "", true)]) { RequiredNodes = new() { ["provider"] = ["node"] } });
        var declared = Release("1.2.0", ["node"]);
        const string local = "1.0.0";
        Assert.AreEqual("1.2.0", repair.SelectVersion("provider", [declared], ["*"], local));
        Assert.AreEqual("1.2.0", repair.SelectVersion("provider", [Release(local, null), declared], ["*"], local));
        Assert.AreEqual(local, repair.SelectVersion("provider", [Release(local, ["node"]), declared], ["*"], local));
        Assert.AreEqual(local, repair.SelectVersion("provider", [declared], ["*", "[1.0.0]"], local));
        Assert.IsNull(repair.SelectVersion("provider", [Release(local, []), declared], ["[1.0.0]"], local));
    }

    [TestMethod]
    public async Task DescribeChanges_UsesTheActualPackagesEnableClosureAndDependentRestarts()
    {
        var repair = new ScenarioRepair(new ScenarioCompatibility(new Dictionary<string, string>
        {
            ["added"] = "*", ["disabled"] = "*", ["older"] = "*", ["incomplete"] = "*"
        }, [new("INCOMPLETE", "incomplete", "", true)])
        {
            RequiredNodes = new() { ["added"] = ["new.id"], ["disabled"] = ["legacy.id"] }
        });
        var disabled = Local("disabled");
        var indirect = Local("indirect");
        var older = Local("older", "2.0.0");
        var incomplete = Local("incomplete");
        var dependent = Local("dependent");
        var unchanged = Local("unchanged");
        HashSet<string> running = ["older", "incomplete", "dependent", "unchanged"];
        var changes = repair.DescribeChanges(
            [Local("added"), disabled, Local("indirect", "2.0.0"), Local("older"), Local("incomplete"), dependent, unchanged],
            [disabled, indirect, older, incomplete, dependent, unchanged], running, running,
            new HashSet<PluginLocalInfo> { older, incomplete, dependent },
            new HashSet<string> { "added", "disabled", "indirect", "older", "incomplete" });

        Assert.IsTrue(await repair.NeedsReplacementAsync("incomplete", ["*"], default));
        Assert.AreEqual(6, changes.Count);
        Assert.IsFalse(changes.ContainsKey("unchanged"));
        StringAssert.Contains(changes["added"], Lang.Get("lang.kitopia.install"));
        StringAssert.Contains(changes["added"], Lang.Get("lang.kitopia.enable"));
        StringAssert.Contains(changes["added"], Lang.Format("lang.kitopia.scenarios.repair_unknown_nodes", "new.id"));
        StringAssert.Contains(changes["disabled"], Lang.Get("lang.kitopia.enable"));
        StringAssert.Contains(changes["disabled"], Lang.Format("lang.kitopia.scenarios.repair_unknown_nodes", "legacy.id"));
        StringAssert.Contains(changes["indirect"], Lang.Get("lang.kitopia.scenarios.repair_indirect"));
        StringAssert.Contains(changes["indirect"], Lang.Get("lang.kitopia.scenarios.repair_upgrade"));
        StringAssert.Contains(changes["indirect"], Lang.Get("lang.kitopia.enable"));
        StringAssert.Contains(changes["older"], "2.0.0 → 1.0.0");
        StringAssert.Contains(changes["older"], Lang.Get("lang.kitopia.scenarios.repair_downgrade"));
        StringAssert.Contains(changes["incomplete"], Lang.Get("lang.kitopia.plugins.reinstall_dependency"));
        StringAssert.Contains(changes["dependent"], Lang.Get("lang.kitopia.scenarios.repair_reload"));
    }

    [TestMethod]
    public async Task Repair_CancelledOrHostIncompatible_DoesNotStartAnOperation()
    {
        var repairable = new ScenarioCompatibility(new Dictionary<string, string> { ["probe"] = "*" },
            [new("MISSING", "probe", "", true)]);
        Assert.IsFalse(await repairable.RepairAsync(new CancellationToken(true)));
        var blocked = repairable with { Issues = [.. repairable.Issues, new("HOST_INCOMPATIBLE", "Kitopia", "")] };
        Assert.IsFalse(await blocked.RepairAsync());
    }

    [TestMethod]
    public Task Confirm_DismissalCancellationAndChangedImpact_NeverGrantConsent() => HeadlessTest.RunAsync(async () =>
    {
        using var lifetime = (ClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        var owner = lifetime.MainWindow = new Window();
        var previous = ServiceManager.Services;
        var original = CustomScenarioManger.CustomScenarios;
        using var existing = new Scenario { Name = "Existing", Dependencies = new() { ["indirect"] = "[1.0.0]" } };
        using var offline = new Scenario
        {
            Name = "Offline",
            OfflineDocument = JsonNode.Parse("""{"Dependencies":{"indirect":"[2.0.0]"}}""")!.AsObject()
        };
        var prompt = new Prompt();
        using var services = new ServiceCollection().AddSingleton<IPromptService>(prompt).BuildServiceProvider();
        var changes = new Dictionary<string, string> { ["indirect"] = "indirect 1.0.0 → 2.0.0" };
        try
        {
            ServiceManager.Services = services;
            CustomScenarioManger.CustomScenarios = [existing, offline];
            owner.Show();
            Assert.IsFalse(await ScenarioRepair.ConfirmAsync(changes, CancellationToken.None));
            StringAssert.Contains(prompt.Request!.Body, changes["indirect"]);
            StringAssert.Contains(prompt.Request.Body, "Existing (indirect [1.0.0])");
            StringAssert.Contains(prompt.Request.Body, "Offline (indirect [2.0.0])");
            using var stop = new CancellationTokenSource();
            prompt.Decide = () => { stop.Cancel(); return true; };
            Assert.IsFalse(await ScenarioRepair.ConfirmAsync(changes, stop.Token));
            prompt.Decide = () => { existing.Dependencies["indirect"] = "[3.0.0]"; return true; };
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                ScenarioRepair.ConfirmAsync(changes, CancellationToken.None));
            prompt.Decide = () => true;
            Assert.IsTrue(await ScenarioRepair.ConfirmAsync(changes, CancellationToken.None));
        }
        finally
        {
            CustomScenarioManger.CustomScenarios = original;
            ServiceManager.Services = previous;
            owner.Close();
        }
    }, HeadlessTest.Profile.Approval);

    private static PluginLocalInfo Local(string sign, string version = "1.0.0") => new()
    {
        PluginBaseInfo = new PluginBaseInfo { NameSign = sign, Version = version, Dependencies = [] }
    };

    private static VersionDetail Release(string version, string[]? nodes)
    {
        var rid = PluginNetworkService.GetCurrentRuntimeIdentifier();
        return new VersionDetail
        {
            Version = version, CanDownload = true, AvailablePlatforms = [rid],
            CompatibilityByPlatform = new()
            {
                [rid] = new PluginPlatformCompatibility
                {
                    Source = "declared", ManifestVersion = 2, SdkVersion = $"[{ServiceManager.SdkVersion}]",
                    ScenarioNodes = nodes
                }
            }
        };
    }

    private sealed class Prompt : IPromptService
    {
        public ConfirmationRequest? Request { get; private set; }
        public Func<bool> Decide { get; set; } = () => false;

        public Task<bool> ConfirmAsync(Window owner, ConfirmationRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(Decide());
        }

        public Task<string?> SelectOptionAsync(Window owner, SelectionPromptRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task ShowDialogAsync(Window owner, NoticeDialogRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
