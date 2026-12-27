using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using Newtonsoft.Json;
using PluginCore;

namespace KitopiaTest.Services;

[TestClass]
public sealed class PluginVersionSelectionTests
{
    private static readonly string Rid = PluginNetworkService.GetCurrentRuntimeIdentifier();

    [TestMethod]
    public void SelectLatestCompatibleVersion_WireSummaryUsesRequestedRidAndIgnoresPluginDependencies()
    {
        var release = JsonConvert.DeserializeObject<VersionDetail>("""
            {
              "version": "2.0.0", "canDownload": true, "availablePlatforms": ["win-arm64", "win-x64"],
              "compatibilityByPlatform": {
                "win-x64": { "source": "declared", "manifestVersion": 2, "sdkVersion": "[9999.0.0]" },
                "win-arm64": {
                  "source": "declared", "manifestVersion": 2, "sdkVersion": "[0.0.0,9999.0.0)",
                  "dependencies": { "not-installed": "[3.0.0]" }, "optionalDependencies": { "extra": "*" }
                }
              }
            }
            """)!;

        Assert.AreEqual("[3.0.0]", release.CompatibilityByPlatform!["win-arm64"].Dependencies["not-installed"]);
        Assert.AreEqual("*", release.CompatibilityByPlatform["win-arm64"].OptionalDependencies["extra"]);
        Assert.AreEqual("2.0.0", PluginNetworkService.SelectLatestCompatibleVersion([release], " WINDOWS-ARM64 "));
        Assert.IsNull(PluginNetworkService.SelectLatestCompatibleVersion([release], "windows"));
        Assert.IsNull(PluginNetworkService.SelectLatestCompatibleVersion([release], "linux-x64"));
    }

    [TestMethod]
    public void SelectInstallCandidate_ExplicitVersionNeverFallsBackToAnotherRelease()
    {
        var allowed = Release(1, "1.0.0", new() { Source = "declared", ManifestVersion = 2, SdkVersion = $"[{ServiceManager.SdkVersion}]" });
        var rejected = Release(2, "2.0.0", new() { Source = "declared", ManifestVersion = 2, SdkVersion = "[9999.0.0]" });
        var unknown = Release(3, "3.0.0", new() { Source = "unknown" });
        VersionDetail[] versions = [unknown, rejected, allowed];

        Assert.IsTrue(rejected.CanDownloadOnCurrentPlatform);
        Assert.IsFalse(rejected.CanInstallOnCurrentPlatform);
        Assert.AreSame(allowed, PluginNetworkService.SelectInstallCandidate(versions));
        Assert.IsNull(PluginNetworkService.SelectInstallCandidate(versions, rejected.Version));
        Assert.IsNull(PluginNetworkService.SelectInstallCandidate(versions, "4.0.0"));
        Assert.IsNull(unknown.CurrentPlatformCompatibility!.SupportsHost);
        Assert.AreSame(unknown, PluginNetworkService.SelectInstallCandidate(versions, unknown.Version));
        Assert.IsNull(PluginNetworkService.SelectInstallCandidate([unknown, rejected]));
        unknown.CanDownload = false;
        Assert.IsNull(PluginNetworkService.SelectInstallCandidate(versions, unknown.Version));
    }

    [TestMethod]
    public void TimelineVersionDetails_LegacyRangeAndSemanticVersionDetermineRecommendationNotLastVersion()
    {
        var legacy = new PluginPlatformCompatibility
        {
            Source = "legacy", ManifestVersion = 1, Dependencies = new() { ["Kitopia"] = $"[{ConfigManger.Version.ToNormalizedString()}]" }
        };
        var older = Release(1, "1.9.0", legacy);
        var recommended = Release(2, "1.10.0", legacy);
        var incompatible = Release(3, "2.0.0", new()
        {
            Source = "legacy", ManifestVersion = 1, Dependencies = new() { ["Kitopia"] = "[9999.0.0]" }
        });
        using var helper = new PluginInfoUiHelper
        {
            OnlinePluginInfo = new OnlinePluginInfo { LastVersion = incompatible.Version },
            VersionDetails = [older, incompatible, recommended]
        };

        Assert.IsFalse(incompatible.CanInstallOnCurrentPlatform);
        Assert.AreSame(recommended, helper.TimelineVersionDetails!.Single(item => item.IsRecommended));
    }

    [TestMethod]
    public void SelectInstallCandidate_OldServerFallbackDoesNotClaimCompatibility()
    {
        var newer = Release(2, "1.2.0", null);
        var older = Release(1, "1.1.0", null);
        using var helper = new PluginInfoUiHelper { VersionDetails = [older, newer] };

        Assert.AreSame(newer, PluginNetworkService.SelectInstallCandidate(helper.VersionDetails!));
        Assert.IsTrue(newer.CanInstallOnCurrentPlatform);
        Assert.IsNull(newer.CurrentPlatformCompatibility);
        Assert.IsFalse(helper.TimelineVersionDetails!.Any(item => item.IsRecommended));

        older.CompatibilityByPlatform = new() { [Rid] = new() { Source = "unknown" } };
        Assert.IsNull(PluginNetworkService.SelectInstallCandidate(helper.VersionDetails!));
        Assert.AreSame(newer, PluginNetworkService.SelectInstallCandidate(helper.VersionDetails!, newer.Version));
    }

    private static VersionDetail Release(int id, string version, PluginPlatformCompatibility? summary) => new()
    {
        Id = id,
        Version = version,
        CanDownload = true,
        AvailablePlatforms = [Rid],
        CompatibilityByPlatform = summary is null ? null : new() { [Rid] = summary }
    };
}
