using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Updates;
using Kitopia.Desktop.Features.Translation;
using Kitopia.Desktop.Features.UI.Updates;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Services;
using Kitopia.Desktop.Startup;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Feature.Downloads;
using PluginCore;
using PluginCore.Config;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class GitHubUpdateServiceTests
{
    [TestMethod]
    [DataRow("0.3.8.0", "v1.0.0-beta.1", true)]
    [DataRow("0.3.8.0", "0.3.8.1", true)]
    [DataRow("1.0.0-beta.1", "V1.0.0-rc.1", true)]
    [DataRow("1.0.0-beta.1", "v1.0.0-beta.1", false)]
    [DataRow("1.1.0-rc.1", "v1.1.0", true)]
    [DataRow("1.2.0-beta.1", "v1.1.0", false)]
    [DataRow("1.0.0-beta.1", "1.0.0-beta.2", true)]
    [DataRow("1.0.0-beta.2", "1.0.0-beta.10", true)]
    [DataRow("1.0.0-beta.10", "1.0.0-beta.2", false)]
    [DataRow("1.0.0-rc.1", "1.0.0", true)]
    [DataRow("1.0.0", "1.0.0-beta.2", false)]
    [DataRow("1.0.0-beta.1+build.1", "1.0.0-beta.1+build.2", false)]
    [DataRow("1.0.0-beta.1+build.1", "1.0.0-beta.2+build.2", true)]
    [DataRow("1.0.0.0", "1.0.0", false)]
    public async Task CheckForUpdatesAsync_SignedManifest_UsesSemanticPrecedence(
        string currentVersion, string latestVersion, bool expectedUpdate)
    {
        var previousVersion = ServiceManager.Version;
        var previousServices = ServiceManager.Services;
        var previousConfigs = ConfigManger.Configs;
        using var fixture = new DownloadFixture();
        var content = new byte[] { 1, 2, 3, 4 };
        var manifest = CreateClientManifest(latestVersion, content);
        var handler = new ArtifactResponseHandler(fixture, manifest, content);
        using var client = new HttpClient(handler);
        using var services = new ServiceCollection().AddSingleton<PluginCore.Notifications.INotificationService, RecordingToast>().BuildServiceProvider();
        ConfigManger.Configs = new Dictionary<string, ConfigBase>
        {
            ["KitopiaConfig"] = new KitopiaConfig { allowPrereleaseUpdates = true }
        };
        ServiceManager.Version = currentVersion;
        ServiceManager.Services = services;
        try
        {
            var (succeeded, update) = await new GitHubUpdateService(client, fixture.Manager).CheckForUpdatesAsync();

            Assert.IsTrue(succeeded);
            Assert.AreEqual(expectedUpdate, update is not null);
            Assert.AreEqual($"/api/v1/download/client/latest?rid={manifest.RuntimeIdentifier}&allowPrerelease=true",
                handler.LatestRequestUri);
            if (expectedUpdate)
            {
                Assert.AreEqual(manifest, update);
                Assert.AreEqual("Signed release notes", update!.ReleaseNotes);
                Assert.AreEqual($"Kitopia{latestVersion.TrimStart('v', 'V')}_{manifest.RuntimeIdentifier}_Installer.exe", update.FileName);
            }
        }
        finally
        {
            ServiceManager.Version = previousVersion;
            ServiceManager.Services = previousServices;
            ConfigManger.Configs = previousConfigs;
        }
    }

    [TestMethod]
    public async Task CheckForUpdatesAsync_204_ReturnsNoUpdateAndUsesStableChannelByDefault()
    {
        var previousVersion = ServiceManager.Version;
        var previousServices = ServiceManager.Services;
        var previousConfigs = ConfigManger.Configs;
        using var fixture = new DownloadFixture();
        var handler = new ArtifactResponseHandler(fixture, null, []);
        using var client = new HttpClient(handler);
        using var services = new ServiceCollection().AddSingleton<PluginCore.Notifications.INotificationService, RecordingToast>().BuildServiceProvider();
        ConfigManger.Configs = new Dictionary<string, ConfigBase>();
        ServiceManager.Version = "1.0.0";
        ServiceManager.Services = services;
        try
        {
            var (succeeded, update) = await new GitHubUpdateService(client, fixture.Manager).CheckForUpdatesAsync();

            Assert.IsTrue(succeeded);
            Assert.IsNull(update);
            Assert.AreEqual($"/api/v1/download/client/latest?rid={GitHubUpdateService.GetRuntimeIdentifier(RuntimeInformation.ProcessArchitecture)}&allowPrerelease=false",
                handler.LatestRequestUri);
        }
        finally
        {
            ServiceManager.Version = previousVersion;
            ServiceManager.Services = previousServices;
            ConfigManger.Configs = previousConfigs;
        }
    }

    [TestMethod]
    [DataRow("rid")]
    [DataRow("legacy")]
    [DataRow("zip")]
    [DataRow("case")]
    [DataRow("invalid-current")]
    [DataRow("invalid-latest")]
    [DataRow("channel")]
    [DataRow("stable-prerelease")]
    [DataRow("opt-out")]
    [DataRow("private")]
    [DataRow("tampered")]
    public async Task CheckForUpdatesAsync_InvalidRelease_ReportsErrorWithoutOfferingDownload(string error)
    {
        var previousVersion = ServiceManager.Version;
        var previousServices = ServiceManager.Services;
        var previousConfigs = ConfigManger.Configs;
        using var fixture = new DownloadFixture();
        var content = new byte[] { 1, 2, 3, 4 };
        var manifest = CreateClientManifest("1.1.0", content);
        manifest = error switch
        {
            "rid" => manifest with { RuntimeIdentifier = manifest.RuntimeIdentifier == "win-x64" ? "win-arm64" : "win-x64" },
            "legacy" => manifest with { FileName = "Kitopia1.1.0_Installer.exe" },
            "zip" => manifest with { FileName = $"Kitopia1.1.0_{manifest.RuntimeIdentifier}.zip" },
            "case" => manifest with { FileName = manifest.FileName.ToLowerInvariant() },
            "invalid-latest" => manifest with { Version = "invalid", FileName = $"Kitopiainvalid_{manifest.RuntimeIdentifier}_Installer.exe" },
            "channel" => manifest with { Channel = "prerelease" },
            "stable-prerelease" => CreateClientManifest("2.0.0-rc.1", content) with { Channel = "stable" },
            "opt-out" => CreateClientManifest("2.0.0-beta.1", content),
            "private" => manifest with { Publication = "private" },
            _ => manifest
        };
        var handler = new ArtifactResponseHandler(fixture, manifest, content) { TamperSignature = error == "tampered" };
        using var client = new HttpClient(handler);
        var toast = new RecordingToast();
        using var services = new ServiceCollection().AddSingleton<PluginCore.Notifications.INotificationService>(toast).BuildServiceProvider();
        ConfigManger.Configs = new() { ["KitopiaConfig"] = new KitopiaConfig { allowPrereleaseUpdates = error != "opt-out" } };
        ServiceManager.Version = error == "invalid-current" ? "invalid" : "1.0.0";
        ServiceManager.Services = services;
        try
        {
            var (succeeded, update) = await new GitHubUpdateService(client, fixture.Manager, toast).CheckForUpdatesAsync();
            Assert.IsFalse(succeeded);
            Assert.IsNull(handler.ContentRequestUri);
            Assert.AreEqual(1, handler.LatestRequests);
            Assert.IsNull(update);
            Assert.AreEqual(1, toast.Notifications.Count);
            Assert.AreEqual(NotificationType.Error, toast.Notifications[0]);
        }
        finally
        {
            ServiceManager.Version = previousVersion;
            ServiceManager.Services = previousServices;
            ConfigManger.Configs = previousConfigs;
        }
    }

    [TestMethod]
    [DataRow(System.Runtime.InteropServices.Architecture.X64, "win-x64")]
    [DataRow(System.Runtime.InteropServices.Architecture.Arm64, "win-arm64")]
    [DataRow(System.Runtime.InteropServices.Architecture.X86, "win-x86")]
    public void GetRuntimeIdentifier_UsesExactArchitecture(System.Runtime.InteropServices.Architecture architecture,
        string expected) => Assert.AreEqual(expected, GitHubUpdateService.GetRuntimeIdentifier(architecture));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DownloadAndLaunchAsync_UsesCheckedIdentityAndHoldsVerifiedFileDuringLaunch(bool tamper)
    {
        using var fixture = new DownloadFixture();
        var content = new byte[] { 5, 4, 3, 2, 1 };
        var manifest = CreateClientManifest("1.1.0", content);
        var handler = new ArtifactResponseHandler(fixture, manifest, content);
        using var client = new HttpClient(handler);
        var service = new GitHubUpdateService(client, fixture.Manager);
        var shell = new RecordingShell();
        var previousVersion = ServiceManager.Version;
        try
        {
            ServiceManager.Version = "1.0.0";
            var (succeeded, update) = await service.CheckForUpdatesAsync();
            Assert.IsTrue(succeeded);
            Assert.IsNotNull(update);
            if (tamper)
            {
                content[0] ^= 1;
                await Assert.ThrowsAsync<CryptographicException>(() =>
                    service.DownloadAndLaunchAsync(update, shell, "--silent", null));
                Assert.IsNull(shell.OpenedPath);
            }
            else
            {
                await service.DownloadAndLaunchAsync(update, shell, "--silent", null);
                Assert.AreEqual(manifest.FileName, Path.GetFileName(shell.OpenedPath));
                Assert.AreEqual("--silent", shell.Arguments);
                Assert.IsTrue(shell.WasLockedDuringOpen);
                CollectionAssert.AreEqual(content, File.ReadAllBytes(shell.OpenedPath!));
            }
            Assert.AreEqual(1, handler.LatestRequests);
            Assert.AreEqual($"/api/v1/download/content/{manifest.ArtifactId}", handler.ContentRequestUri);
        }
        finally
        {
            ServiceManager.Version = previousVersion;
            if (shell.OpenedPath is not null) Directory.Delete(Path.GetDirectoryName(shell.OpenedPath)!, true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CheckUpdate_IndexTranslate_TranslatesSignedNotesAndFallsBackOnFailure(bool translationFails)
    {
        const string notes = "## What's Changed\n* Fix file preview selection.\n* Preserve translucent card backgrounds.\n\nFull Changelog: https://github.com/Maklith/kitopia/compare/1.0.0...1.1.0";
        const string translated = "## 更新内容\n* 修复文件预览选择。\n* 保留卡片半透明背景。\n\n完整变更：https://github.com/Maklith/kitopia/compare/1.0.0...1.1.0";
        var previousVersion = ServiceManager.Version;
        var previousServices = ServiceManager.Services;
        var previousConfigs = ConfigManger.Configs;
        using var fixture = new DownloadFixture();
        var content = new byte[] { 1 };
        var manifest = CreateClientManifest("1.1.0", content) with { ReleaseNotes = notes };
        var requests = 0;
        var translationCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ArtifactResponseHandler(fixture, manifest, content)
        {
            TranslationResponse = async (request, cancellationToken) =>
            {
                requests++;
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var message = payload.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
                Assert.AreEqual($"请将以下文本翻译为简体中文，直接输出翻译结果，不要进行任何解释。\n\n{notes}", message);
                var response = new HttpResponseMessage(translationFails ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { message = new { content = translated }, finish_reason = "stop" } }
                    }))
                };
                translationCompleted.TrySetResult(true);
                return response;
            }
        };
        using var client = new HttpClient(handler);
        var toast = new RecordingToast();
        ReleaseNotesDialogViewModel? openedDialog = null;
        var dialogPresented = new TaskCompletionSource<ReleaseNotesDialogViewModel>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = new ServiceCollection()
            .AddSingleton<PluginCore.Notifications.INotificationService>(toast)
            .AddSingleton(new GitHubUpdateService(client, fixture.Manager))
            .AddSingleton<IConfigService, ConfigManger>()
            .AddSingleton(new IndexTranslationService(client))
            .AddSingleton<BingTranslationService>()
            .AddSingleton<ITranslationService, TranslationService>()
            .BuildServiceProvider();
        ConfigManger.Configs = new Dictionary<string, ConfigBase>
        {
            ["KitopiaConfig"] = new KitopiaConfig { language = "zh-CN", translationProvider = TranslationProvider.IndexTranslate }
        };
        ServiceManager.Version = "1.0.0";
        ServiceManager.Services = services;
        try
        {
            var appService = CreateApplication(services, vm =>
            {
                openedDialog = vm;
                dialogPresented.TrySetResult(vm);
                return WaitForTranslationThenCancelAsync(vm, translationCompleted.Task, translationFails ? notes : translated);
            });
            toast.ClickOnShow = true;
            var keepChecking = await appService.CheckUpdate(false);

            Assert.IsFalse(keepChecking);
            Assert.AreEqual(1, requests);
            Assert.HasCount(1, toast.Requests);
            Assert.IsFalse(toast.Requests[0].Body.Contains(notes, StringComparison.Ordinal));
            Assert.IsFalse(toast.Requests[0].Body.Contains(translated, StringComparison.Ordinal));
            Assert.IsTrue(toast.Requests[0].DismissOnClick);
            Assert.IsNotNull(openedDialog);
            Assert.AreEqual(translationFails ? notes : translated, openedDialog!.Markdown);
        }
        finally
        {
            ServiceManager.Version = previousVersion;
            ServiceManager.Services = previousServices;
            ConfigManger.Configs = previousConfigs;
        }
    }

    private static async Task<bool> WaitForTranslationThenCancelAsync(
        ReleaseNotesDialogViewModel viewModel,
        Task translationCompleted,
        string expectedMarkdown)
    {
        await translationCompleted.WaitAsync(TimeSpan.FromSeconds(5));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline &&
               !string.Equals(viewModel.Markdown, expectedMarkdown, StringComparison.Ordinal))
        {
            await Task.Delay(20);
        }

        viewModel.CancelUpdateCommand.Execute(null);
        return true;
    }

    [TestMethod]
    [DataRow(UpdatePromptChoice.None, true)]
    [DataRow(UpdatePromptChoice.Cancel, false)]
    [DataRow(UpdatePromptChoice.AllowSilent, true)]
    public async Task CheckUpdate_DialogAction_DrivesUpdatePromptDecision(
        UpdatePromptChoice choice, bool expectedKeepChecking)
    {
        var previousVersion = ServiceManager.Version;
        var previousServices = ServiceManager.Services;
        var previousConfigs = ConfigManger.Configs;
        using var fixture = new DownloadFixture();
        byte[] content = [1, 2, 3];
        var manifest = CreateClientManifest("1.1.0", content) with { ReleaseNotes = "## Notes\n* Item" };
        var handler = new ArtifactResponseHandler(fixture, manifest, content);
        using var client = new HttpClient(handler);
        var toast = new RecordingToast { ClickOnShow = true };
        var shell = new RecordingShell { FailLaunch = true };
        var storePath = Path.Combine(Path.GetTempPath(), $"kitopia-rn-{Guid.NewGuid():N}.json");
        var store = new ReleaseNotesStore(storePath);
        using var services = new ServiceCollection()
            .AddSingleton<PluginCore.Notifications.INotificationService>(toast)
            .AddSingleton<IDesktopShell>(shell)
            .AddSingleton(store)
            .AddSingleton(new GitHubUpdateService(client, fixture.Manager))
            .BuildServiceProvider();
        var config = JsonSerializer.Deserialize<KitopiaConfig>("{}", ConfigManger.DefaultOptions)!;
        config.Name = $"TestDialogAction-{Guid.NewGuid():N}";
        var configPath = KitopiaPaths.GetConfigFilePath(config.Name);
        ConfigManger.Configs = new() { ["KitopiaConfig"] = config, [config.Name] = config };
        ServiceManager.Version = "1.0.0";
        ServiceManager.Services = services;
        try
        {
            var appService = CreateApplication(services, vm =>
            {
                Assert.AreEqual("## Notes\n* Item", vm.Markdown);
                switch (choice)
                {
                    case UpdatePromptChoice.Cancel:
                        vm.CancelUpdateCommand.Execute(null);
                        break;
                    case UpdatePromptChoice.AllowSilent:
                        vm.AllowSilentUpdateCommand.Execute(null);
                        break;
                    default:
                        vm.CloseCommand.Execute(null);
                        break;
                }
                return Task.FromResult(true);
            });

            var keepChecking = await appService.CheckUpdate(false);

            Assert.AreEqual(expectedKeepChecking, keepChecking);
            Assert.AreEqual(choice == UpdatePromptChoice.AllowSilent, config.allowSilentUpdates);
            Assert.AreEqual(choice == UpdatePromptChoice.AllowSilent, shell.OpenedPath is not null);
            // Failed installer launch must not persist pending release notes.
            Assert.IsNull(store.PromotePendingForCurrentVersion("1.1.0"));
        }
        finally
        {
            ServiceManager.Version = previousVersion;
            ServiceManager.Services = previousServices;
            ConfigManger.Configs = previousConfigs;
            File.Delete(configPath);
            File.Delete(storePath);
        }
    }

    [TestMethod]
    [DataRow(false, false, null)]
    [DataRow(false, false, 0)]
    [DataRow(false, false, 1)]
    [DataRow(false, false, 2)]
    [DataRow(true, false, null)]
    [DataRow(true, true, 1)]
    public async Task CheckUpdate_OnlyExplicitOptInPersistsAndBackgroundUpdatesSilently(
        bool enabled, bool manual, int? button)
    {
        var previousVersion = ServiceManager.Version;
        var previousServices = ServiceManager.Services;
        var previousConfigs = ConfigManger.Configs;
        using var fixture = new DownloadFixture();
        byte[] content = [1, 2, 3];
        var handler = new ArtifactResponseHandler(fixture, CreateClientManifest("1.1.0", content), content);
        using var client = new HttpClient(handler);
        var toast = new RecordingToast { Button = button };
        var shell = new RecordingShell { FailLaunch = true };
        using var services = new ServiceCollection()
            .AddSingleton<PluginCore.Notifications.INotificationService>(toast)
            .AddSingleton<IDesktopShell>(shell)
            .AddSingleton(new GitHubUpdateService(client, fixture.Manager))
            .BuildServiceProvider();
        var config = JsonSerializer.Deserialize<KitopiaConfig>("{}", ConfigManger.DefaultOptions)!;
        Assert.IsFalse(config.allowSilentUpdates);
        config.allowSilentUpdates = enabled;
        config.createShortcutsOnUpdate = enabled;
        config.Name = $"TestSilentUpdate-{Guid.NewGuid():N}";
        var path = KitopiaPaths.GetConfigFilePath(config.Name);
        ConfigManger.Configs = new() { ["KitopiaConfig"] = config, [config.Name] = config };
        ServiceManager.Version = "1.0.0";
        ServiceManager.Services = services;
        try
        {
            var lifetime = new RecordingLifetime();
            var keepChecking = await CreateApplication(services, lifetime: lifetime).CheckUpdate(manual);
            Assert.IsFalse(lifetime.ExitRequested);
            Assert.AreEqual(button != 1, keepChecking);
            if (enabled && !manual) Assert.IsEmpty(toast.Requests);
            else
            {
                var offer = toast.Requests.Single();
                Assert.IsNull(offer.OnDismiss);
                Assert.HasCount(enabled ? 2 : 3, offer.Actions);
                Assert.AreEqual(Lang.Get("lang.kitopia.download_and_update"), offer.Actions[0].Label);
                Assert.AreEqual(Lang.Get("lang.kitopia.cancel"), offer.Actions[1].Label);
                if (!enabled) Assert.AreEqual(Lang.Get("lang.kitopia.allow_silent_updates"), offer.Actions[^1].Label);
            }
            Assert.AreEqual(enabled || button == 2, config.allowSilentUpdates);
            Assert.AreEqual(button == 2, File.Exists(path));
            if (button == 2)
                Assert.IsTrue(JsonSerializer.Deserialize<KitopiaConfig>(File.ReadAllText(path), ConfigManger.DefaultOptions)!.allowSilentUpdates);
            Assert.AreEqual(button == 0, toast.ProgressShown);
            if (button is 0 or 2 || enabled && !manual)
            {
                Assert.AreEqual(enabled ? "--silent" : "--silent --no-shortcuts", shell.Arguments);
                Assert.IsTrue(shell.WasLockedDuringOpen);
                Assert.AreEqual(NotificationType.Error, toast.Notifications.Last());
            }
            else Assert.IsNull(handler.ContentRequestUri);
        }
        finally
        {
            ServiceManager.Version = previousVersion;
            ServiceManager.Services = previousServices;
            ConfigManger.Configs = previousConfigs;
            File.Delete(path);
        }
    }

    [TestMethod]
    [DataRow(true, false, null, true)]
    [DataRow(false, false, 2, true)]
    [DataRow(true, true, 0, false)]
    public async Task CheckUpdate_SuccessfulLaunch_StoresActualModeWithReleaseNotes(
        bool enabled, bool manual, int? button, bool expectedSilent)
    {
        var previousVersion = ServiceManager.Version;
        var previousConfigs = ConfigManger.Configs;
        using var fixture = new DownloadFixture();
        byte[] content = [1, 2, 3];
        using var client = new HttpClient(new ArtifactResponseHandler(fixture, CreateClientManifest("1.1.0", content), content));
        var config = JsonSerializer.Deserialize<KitopiaConfig>("{}", ConfigManger.DefaultOptions)!;
        config.Name = $"TestUpdateMode-{Guid.NewGuid():N}";
        config.allowSilentUpdates = enabled;
        var path = KitopiaPaths.GetConfigFilePath(config.Name);
        var storePath = path + ".notes";
        using var services = new ServiceCollection()
            .AddSingleton<PluginCore.Notifications.INotificationService>(new RecordingToast { Button = button })
            .AddSingleton(new ReleaseNotesStore(storePath))
            .AddSingleton(new GitHubUpdateService(client, fixture.Manager))
            .BuildServiceProvider();
        ConfigManger.Configs = new() { ["KitopiaConfig"] = config, [config.Name] = config };
        ServiceManager.Version = "1.0.0";
        try
        {
            var lifetime = new RecordingLifetime();
            await CreateApplication(services, lifetime: lifetime).CheckUpdate(manual);
            Assert.IsTrue(lifetime.ExitRequested);
            var notes = new ReleaseNotesStore(storePath).PromotePendingForCurrentVersion("1.1.0");
            Assert.IsNotNull(notes);
            Assert.AreEqual(expectedSilent, notes.WasSilentUpdate);
        }
        finally
        {
            ServiceManager.Version = previousVersion;
            ConfigManger.Configs = previousConfigs;
            File.Delete(path);
            File.Delete(storePath);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task PostUpdateNotes_OnlySilentInstallWaitsForVisibleMainWindow(bool silent) =>
        HeadlessTest.RunAsync(async () =>
        {
            using var lifetime = HeadlessTest.ApprovalLifetime;
            var other = new Window
            {
                Content = new Ursa.Controls.OverlayDialogHost { HostId = "LocalHost", IsAnimationDisabled = true }
            };
            var owner = lifetime.MainWindow = new Window
            {
                Width = 900, Height = 680, WindowState = WindowState.Minimized,
                Content = new Ursa.Controls.OverlayDialogHost { HostId = "LocalHost", IsAnimationDisabled = true }
            };
            var previousVersion = ServiceManager.Version;
            var path = Path.Combine(Path.GetTempPath(), $"kitopia-notes-{Guid.NewGuid():N}.json");
            var store = new ReleaseNotesStore(path);
            using var services = new ServiceCollection().AddSingleton(store)
                .AddSingleton<INavigationService, NavigationService>().BuildServiceProvider();
            ServiceManager.Services = services;
            ServiceManager.Version = "1.1.0";
            try
            {
                // Register the same host ID first so an unscoped lookup can select the wrong window.
                other.Show();
                Dispatcher.UIThread.RunJobs();
                store.SavePending("1.1.0", "## Notes", wasSilentUpdate: silent);
                if (silent)
                {
                    using var stop = new CancellationTokenSource();
                    var startup = new DesktopStartupRunner(services, Serilog.Log.Logger, new RecordingLifetime(stop.Token));
                    var deferred = startup.ShowPendingReleaseNotesIfUpdatedAsync();
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsFalse(owner.IsVisible);
                    Assert.IsFalse(deferred.IsCompleted);
                    await stop.CancelAsync();
                    await deferred.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.IsTrue(new ReleaseNotesStore(path).GetCurrent("1.1.0")!.WasSilentUpdate);
                }

                var runner = new DesktopStartupRunner(services, Serilog.Log.Logger, new RecordingLifetime());
                var displaying = runner.ShowPendingReleaseNotesIfUpdatedAsync();
                Dispatcher.UIThread.RunJobs();
                if (silent)
                {
                    Assert.IsFalse(owner.IsVisible);
                    owner.Show();
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreEqual(WindowState.Minimized, owner.WindowState);
                    Assert.IsFalse(owner.GetVisualDescendants().OfType<ReleaseNotesDialog>().Any());
                    owner.Hide();
                    owner.Show();
                    owner.WindowState = WindowState.Normal;
                }
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(owner.IsVisible);
                Assert.AreEqual(WindowState.Normal, owner.WindowState);
                Assert.IsFalse(other.GetVisualDescendants().OfType<ReleaseNotesDialog>().Any(),
                    "Release notes must not appear on another window with the same host ID.");
                var dialog = owner.GetVisualDescendants().OfType<ReleaseNotesDialog>().Single();
                ((ReleaseNotesDialogViewModel)dialog.DataContext!).Close();
                await displaying.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsNull(store.PromotePendingForCurrentVersion("1.1.0"));
                Assert.IsNotNull(store.GetCurrent("1.1.0"));
            }
            finally
            {
                ServiceManager.Version = previousVersion;
                owner.Close();
                other.Close();
                File.Delete(path);
            }
        }, HeadlessTest.Profile.Approval);

    private static ArtifactManifest CreateClientManifest(string version, byte[] bytes)
    {
        var cleanVersion = version.StartsWith('v') || version.StartsWith('V') ? version[1..] : version;
        var rid = GitHubUpdateService.GetRuntimeIdentifier(RuntimeInformation.ProcessArchitecture);
        return new ArtifactManifest(Guid.NewGuid(), "client", version, 1, rid,
            $"Kitopia{cleanVersion}_{rid}_Installer.exe",
            bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(bytes)), DateTimeOffset.UtcNow)
        {
            Product = "kitopia",
            Channel = NuGet.Versioning.NuGetVersion.Parse(cleanVersion).IsPrerelease ? "prerelease" : "stable",
            PackageType = "installer",
            Sequence = 1,
            ReleaseNotes = "Signed release notes"
        };
    }

    [TestMethod]
    public async Task CheckUpdate_WithMatchingBackendReleaseNotesOverride_SkipsTranslationAndKeepsSignedOriginal()
    {
        const string signedNotes = "Raw signed commit log";
        const string curatedZh = "## 精选更新\n- 支持后端多语言覆盖";
        var previousVersion = ServiceManager.Version;
        var previousServices = ServiceManager.Services;
        var previousConfigs = ConfigManger.Configs;
        using var fixture = new DownloadFixture();
        var content = new byte[] { 1 };
        var manifest = CreateClientManifest("1.1.0", content) with { ReleaseNotes = signedNotes };
        var translationRequests = 0;
        var handler = new ArtifactResponseHandler(fixture, manifest, content)
        {
            OverrideResponse = request =>
            {
                Assert.AreEqual("/api/v1/download/client/release-notes?version=1.1.0&lang=zh-CN",
                    request.RequestUri!.PathAndQuery);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        flag = true,
                        data = new
                        {
                            version = "1.1.0",
                            language = "zh-cn",
                            releaseNotes = curatedZh,
                            updatedAt = DateTimeOffset.UtcNow
                        }
                    }))
                };
            },
            TranslationResponse = (_, _) =>
            {
                translationRequests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }
        };
        using var client = new HttpClient(handler);
        var toast = new RecordingToast { ClickOnShow = true };
        ReleaseNotesDialogViewModel? opened = null;
        using var services = new ServiceCollection()
            .AddSingleton<PluginCore.Notifications.INotificationService>(toast)
            .AddSingleton(new GitHubUpdateService(client, fixture.Manager))
            .AddSingleton<IConfigService, ConfigManger>()
            .AddSingleton(new IndexTranslationService(client))
            .AddSingleton<BingTranslationService>()
            .AddSingleton<ITranslationService, TranslationService>()
            .BuildServiceProvider();
        ConfigManger.Configs = new Dictionary<string, ConfigBase>
        {
            ["KitopiaConfig"] = new KitopiaConfig { language = "zh-CN", translationProvider = TranslationProvider.IndexTranslate }
        };
        ServiceManager.Version = "1.0.0";
        ServiceManager.Services = services;
        try
        {
            var appService = CreateApplication(services, vm =>
            {
                opened = vm;
                vm.Close();
                return Task.FromResult(true);
            });
            await appService.CheckUpdate(false);

            Assert.AreEqual(0, translationRequests);
            Assert.IsNotNull(opened);
            Assert.AreEqual(curatedZh, opened.Markdown);
            Assert.AreEqual(signedNotes, opened.OriginalMarkdown);
            Assert.IsTrue(opened.HasTranslationToggle);
            opened.ToggleOriginalCommand.Execute(null);
            Assert.AreEqual(signedNotes, opened.Markdown);
        }
        finally
        {
            ServiceManager.Version = previousVersion;
            ServiceManager.Services = previousServices;
            ConfigManger.Configs = previousConfigs;
        }
    }

    [TestMethod]
    public async Task GetReleaseNotesOverrideAsync_HandlesNoContentAndFailureGracefully()
    {
        using var fixture = new DownloadFixture();
        HttpResponseMessage nextResponse = new(HttpStatusCode.NoContent);
        var handler = new ArtifactResponseHandler(fixture, null, [])
        {
            OverrideResponse = _ => nextResponse
        };
        using var client = new HttpClient(handler);
        var service = new GitHubUpdateService(client, fixture.Manager);

        Assert.IsNull(await service.GetReleaseNotesOverrideAsync("1.8.0", "zh-CN"));

        nextResponse = new HttpResponseMessage(HttpStatusCode.InternalServerError);
        Assert.IsNull(await service.GetReleaseNotesOverrideAsync("1.8.0", "zh-CN"));

        nextResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{not-json") };
        Assert.IsNull(await service.GetReleaseNotesOverrideAsync("1.8.0", "zh-CN"));

        nextResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"flag":false,"data":{"releaseNotes":"ignored"}}""")
        };
        Assert.IsNull(await service.GetReleaseNotesOverrideAsync("1.8.0", "zh-CN"));
    }

    [TestMethod]
    public async Task CheckUpdate_WithMismatchedOverrideLanguage_FallsBackToSignedNotes()
    {
        const string signedNotes = "Signed English notes";
        const string wrongOverride = "## 誤って返された繁体字";
        var previousVersion = ServiceManager.Version;
        var previousServices = ServiceManager.Services;
        var previousConfigs = ConfigManger.Configs;
        using var fixture = new DownloadFixture();
        var content = new byte[] { 1 };
        var manifest = CreateClientManifest("1.1.0", content) with { ReleaseNotes = signedNotes };
        var handler = new ArtifactResponseHandler(fixture, manifest, content)
        {
            OverrideResponse = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    flag = true,
                    data = new
                    {
                        version = "1.1.0",
                        language = "zh-tw",
                        releaseNotes = wrongOverride,
                        updatedAt = DateTimeOffset.UtcNow
                    }
                }))
            },
            TranslationResponse = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
        };
        using var client = new HttpClient(handler);
        var toast = new RecordingToast { ClickOnShow = true };
        ReleaseNotesDialogViewModel? opened = null;
        using var services = new ServiceCollection()
            .AddSingleton<PluginCore.Notifications.INotificationService>(toast)
            .AddSingleton(new GitHubUpdateService(client, fixture.Manager))
            .AddSingleton<IConfigService, ConfigManger>()
            .AddSingleton(new IndexTranslationService(client))
            .AddSingleton<BingTranslationService>()
            .AddSingleton<ITranslationService, TranslationService>()
            .BuildServiceProvider();
        ConfigManger.Configs = new Dictionary<string, ConfigBase>
        {
            ["KitopiaConfig"] = new KitopiaConfig { language = "zh-CN", translationProvider = TranslationProvider.IndexTranslate }
        };
        ServiceManager.Version = "1.0.0";
        ServiceManager.Services = services;
        try
        {
            var appService = CreateApplication(services, vm =>
            {
                opened = vm;
                vm.Close();
                return Task.FromResult(true);
            });
            await appService.CheckUpdate(false);

            Assert.IsNotNull(opened);
            Assert.AreEqual(signedNotes, opened.OriginalMarkdown);
            Assert.AreEqual(signedNotes, opened.Markdown);
        }
        finally
        {
            ServiceManager.Version = previousVersion;
            ServiceManager.Services = previousServices;
            ConfigManger.Configs = previousConfigs;
        }
    }

    private sealed class ArtifactResponseHandler(
        DownloadFixture fixture, ArtifactManifest? manifest, byte[] content) : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? OverrideResponse { get; init; }
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? TranslationResponse { get; init; }
        public int LatestRequests { get; private set; }
        public bool TamperSignature { get; init; }
        public string? LatestRequestUri { get; private set; }
        public string? ContentRequestUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "index-translate.bilibili.com" && TranslationResponse is not null)
                return await TranslationResponse(request, cancellationToken);
            Assert.AreEqual(HttpMethod.Get, request.Method);
            HttpResponseMessage response;
            if (uri.AbsolutePath == "/api/v1/download/trust") response = fixture.TrustResponse();
            else if (uri.AbsolutePath == "/api/v1/download/client/release-notes")
                response = OverrideResponse?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.NoContent);
            else if (uri.AbsolutePath.StartsWith("/api/v1/download/content/", StringComparison.Ordinal))
            {
                ContentRequestUri = uri.PathAndQuery;
                response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
                response.Headers.ETag = new($"\"sha256-{manifest!.Sha256}\"");
            }
            else
            {
                Assert.AreEqual("/api/v1/download/client/latest", uri.AbsolutePath);
                LatestRequests++;
                LatestRequestUri = uri.PathAndQuery;
                if (manifest is null) response = new HttpResponseMessage(HttpStatusCode.NoContent);
                else if (!TamperSignature) response = fixture.ManifestResponse(manifest);
                else
                {
                    var signed = fixture.Sign(manifest);
                    signed.Signature[0] ^= 1;
                    response = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(
                            new { flag = true, data = signed }, ArtifactProtocol.Json))
                    };
                }
            }
            response.RequestMessage = request;
            return response;
        }
    }

    private static ApplicationService CreateApplication(IServiceProvider services,
        Func<ReleaseNotesDialogViewModel, Task<bool>>? presenter = null, RecordingLifetime? lifetime = null) =>
        new(services.GetRequiredService<GitHubUpdateService>(),
            services.GetRequiredService<PluginCore.Notifications.INotificationService>(),
            services.GetService<IDesktopShell>() ?? new RecordingShell(), lifetime ?? new RecordingLifetime(),
            services.GetService<ReleaseNotesStore>(), presenter);

    private sealed class RecordingLifetime(CancellationToken stopping = default) : IDesktopLifetime
    {
        public bool ExitRequested { get; private set; }
        public CancellationToken Stopping => stopping;
        public Task RestartAsync() => throw new NotSupportedException();
        public Task ExitAsync(int exitCode = 0)
        {
            ExitRequested = true;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingShell : IDesktopShell
    {
        public string? OpenedPath { get; private set; }
        public string? Arguments { get; private set; }
        public bool WasLockedDuringOpen { get; private set; }
        public bool FailLaunch { get; init; }

        public void Open(string path, string? arguments = "", string? workingDirectory = "") =>
            throw new AssertFailedException("The installer must use a confirmed launch.");

        public void LaunchExecutable(string path, string arguments, string? workingDirectory = null)
        {
            OpenedPath = path;
            Arguments = arguments;
            try
            {
                using var write = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            }
            catch (IOException)
            {
                WasLockedDuringOpen = true;
            }
            if (FailLaunch) throw new IOException("Simulated installer launch failure");
        }

        public void RunAsAdmin(string path, string arguments = "") => throw new NotSupportedException();
        public void OpenFolderAndSelect(string path) => throw new NotSupportedException();
    }

    private sealed class RecordingToast : PluginCore.Notifications.INotificationService, PluginCore.Notifications.INotificationProgress
    {
        public int? Button { get; init; }
        public bool ClickOnShow { get; set; }
        public bool ProgressShown { get; private set; }
        public List<NotificationType> Notifications { get; } = [];
        public List<PluginCore.Notifications.NotificationMessage> Requests { get; } = [];
        public Task NotifyAsync(string title, string body,
            PluginCore.Notifications.NotificationSeverity severity = PluginCore.Notifications.NotificationSeverity.Info)
        {
            Notifications.Add(severity switch
            {
                PluginCore.Notifications.NotificationSeverity.Success => NotificationType.Success,
                PluginCore.Notifications.NotificationSeverity.Warning => NotificationType.Warning,
                PluginCore.Notifications.NotificationSeverity.Error => NotificationType.Error,
                _ => NotificationType.Information
            });
            return Task.CompletedTask;
        }
        public Task NotifyAsync(PluginCore.Notifications.NotificationMessage message)
        {
            Requests.Add(message);
            if (ClickOnShow) message.OnClick?.Invoke();
            else if (Button is int button) message.Actions[button].Callback!();
            return NotifyAsync(message.Title, message.Body, message.Severity);
        }
        public PluginCore.Notifications.INotificationProgress StartProgress(string title, string body,
            PluginCore.Notifications.NotificationSeverity severity = PluginCore.Notifications.NotificationSeverity.Info,
            double initialPercent = 0, bool isIndeterminate = false)
        {
            ProgressShown = true;
            return this;
        }
        public void Report(double? percent = null, string? body = null, string? title = null, bool? isIndeterminate = null) { }
        public void Complete(string? body = null, string? title = null, TimeSpan? duration = null) { }
        public void Fail(string? body = null, string? title = null, TimeSpan? duration = null) => Notifications.Add(NotificationType.Error);
        public void Dismiss() { }
    }
}
