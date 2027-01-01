using CommunityToolkit.Mvvm.Messaging;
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
    public async Task TimelineVersionDetails_BindingsSharePendingRequestAndProjectionUntilHistoryChanges()
    {
        var response = new TaskCompletionSource<List<VersionDetail>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        using var helper = new PluginInfoUiHelper
        {
            PluginBaseInfo = new PluginBaseInfo { NameSign = "first" },
            FetchVersionDetails = (sign, _, _) =>
            {
                requests++;
                return sign == "first" ? response.Task : Task.FromResult<List<VersionDetail>?>([]);
            }
        };
        helper.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(helper.TimelineVersionDetails)) loaded.TrySetResult();
        };
        Assert.IsNull(helper.TimelineVersionDetails?.Count);
        Assert.IsNull(helper.TimelineVersionDetails);
        Assert.IsNull(helper.VersionDetails);
        Assert.AreEqual(1, requests);
        var current = Release(1, "1.0.0", null);
        current.IsCurrent = true;
        var audit = Release(1, "1.0.0", null);
        audit.AuditEntryId = 10;
        response.SetResult([audit, current]);
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var timeline = helper.TimelineVersionDetails!;
        Assert.AreSame(current, timeline.Single());
        Assert.AreSame(audit, current.Events.Single());
        helper.OnlinePluginInfo = new OnlinePluginInfo { LastVersion = "2.0.0" };
        Assert.AreSame(timeline, helper.TimelineVersionDetails);
        var replacement = Release(2, "2.0.0", null);
        helper.VersionDetails = [replacement];
        Assert.AreSame(replacement, helper.TimelineVersionDetails!.Single());
        helper.PluginBaseInfo = new PluginBaseInfo { NameSign = "second" };
        Assert.IsEmpty(helper.TimelineVersionDetails!);
        Assert.AreEqual(2, requests);
    }

    [TestMethod]
    public void TimelineVersionDetails_FailureCanRetryAndDisposalCancelsPendingRequest()
    {
        var attempts = 0;
        CancellationToken pending = default;
        using var helper = new PluginInfoUiHelper
        {
            PluginBaseInfo = new PluginBaseInfo { NameSign = "retry" },
            FetchVersionDetails = (_, _, token) =>
            {
                if (++attempts == 1) return Task.FromResult<List<VersionDetail>?>(null);
                pending = token;
                return WaitForCancellationAsync(token);
            }
        };
        Assert.IsNull(helper.TimelineVersionDetails);
        Assert.IsNull(helper.TimelineVersionDetails);
        Assert.AreEqual(2, attempts);
        helper.Dispose();
        Assert.IsTrue(pending.IsCancellationRequested);
        Assert.IsNull(helper.TimelineVersionDetails);
        Assert.AreEqual(2, attempts);

        static async Task<List<VersionDetail>?> WaitForCancellationAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return null;
        }
    }

    [TestMethod]
    public async Task CanUpdate_RepeatedBindingsSharePendingCheckAndCacheVersion()
    {
        var response = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var info = new PluginBaseInfo { NameSign = "update-check", Version = "1.0.0" };
        using var helper = new PluginInfoUiHelper
        {
            PluginBaseInfo = info,
            PluginLocalInfo = new PluginLocalInfo { PluginBaseInfo = info },
            FetchLatestVersion = (_, _) =>
            {
                requests++;
                return response.Task;
            }
        };
        helper.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(helper.CanUpdate)) loaded.TrySetResult();
        };
        Assert.IsNull(helper.CanUpdate);
        Assert.IsNull(helper.CanUpdate);
        Assert.AreEqual(1, requests);
        response.SetResult("1.1.0");
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(true, helper.CanUpdate);
        Assert.AreEqual("1.1.0", helper.CanUpdateVersion);
        Assert.AreEqual(1, requests);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task CanUpdate_ReloadOrDispose_RejectsLateVersionAndKeepsNewResult()
    {
        var response = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var info = new PluginBaseInfo { NameSign = "reload-update-check", Version = "1.0.0" };
        var local = new PluginLocalInfo { PluginBaseInfo = info };
        using var helper = new PluginInfoUiHelper
        {
            PluginBaseInfo = info,
            PluginLocalInfo = local,
            FetchLatestVersion = (_, _) => ++requests == 2 ? Task.FromResult<string?>("2.0.0") : response.Task
        };
        var stale = helper.CheckCanUpdate(default);
        Assert.IsNull(helper.CanUpdate);
        WeakReferenceMessenger.Default.Send(new PluginsReloaded());
        helper.PluginLocalInfo = local;
        Assert.AreEqual(true, helper.CanUpdate);
        Assert.AreEqual("2.0.0", helper.CanUpdateVersion);
        response.SetResult("1.0.0");
        await stale;
        Assert.AreEqual(true, helper.CanUpdate);
        Assert.AreEqual("2.0.0", helper.CanUpdateVersion);

        WeakReferenceMessenger.Default.Send(new PluginsReloaded());
        Assert.IsNull(helper.CanUpdateVersion);
        helper.PluginLocalInfo = local;
        response = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = helper.CheckCanUpdate(default);
        helper.Dispose();
        response.SetResult("3.0.0");
        await pending;
        Assert.AreEqual(false, helper.CanUpdate);
        Assert.IsNull(helper.CanUpdateVersion);
        Assert.AreEqual(3, requests);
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
