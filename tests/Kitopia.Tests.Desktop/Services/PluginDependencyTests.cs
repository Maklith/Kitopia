using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.UI.UiControls.Plugin;
using Kitopia.Desktop.Features.ViewModel.Pages.plugin;
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Desktop.Pages;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Media;
using Rect = Avalonia.Rect;
using HostLang = Kitopia.Feature.Localization.Lang;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class PluginDependencyTests
{
    [TestMethod]
    public async Task OptionalDependency_EnabledFfmpegWithMissingFiles_OffersRepairUntilComplete()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "kitopia-optional-ffmpeg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var installed = new PluginLocalInfo
            {
                PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaffmpeg", Name = "Kitopia FFmpeg", Version = "1.0.0" }
            };
            using var services = new ServiceCollection().AddSingleton(new Ffmpeg(directory)).BuildServiceProvider();
            var plugin = new Plugin(installed);
            typeof(Plugin).GetProperty(nameof(Plugin.ServiceProvider))!.SetValue(plugin, services);
            var enabled = (IDictionary<string, Plugin>)typeof(PluginManager)
                .GetField("EnablePlugins", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var installedField = typeof(PluginManager).GetField("AllPluginInfos", BindingFlags.NonPublic | BindingFlags.Static)!;
            var previousInstalled = installedField.GetValue(null);
            var extension = new PluginLocalInfo
            {
                PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex", Version = "1.9.1" }
            };
            installedField.SetValue(null, new[] { installed, extension });
            try
            {
                var dependencies = new Dictionary<string, string> { ["kitopiaffmpeg"] = "*" };
                var service = ScenarioDependencies.LegacyMediaRequirement;
                var issues = ScenarioDependencies.CheckVersions(dependencies, service);
                Assert.AreEqual("DISABLED", issues.Single().Code);
                Assert.IsNotNull(issues.Single().AdditionalRange);
                var repair = new ScenarioRepair(new ScenarioCompatibility(dependencies, issues) { AdditionalRequirement = service });
                enabled.Add("kitopiaffmpeg", plugin);
                var incomplete = Assert.ThrowsExactly<ScenarioCompatibilityException>(repair.ValidateApplied);
                Assert.AreEqual("INCOMPLETE", incomplete.Compatibility.Issues.Single().Code);
                using var owner = new PluginInfoUiHelper { PluginBaseInfo = new PluginBaseInfo
                {
                    NameSign = "kitopiaex", OptionalDependencies = new() { ["kitopiaffmpeg"] = "[1.0.0,2.0.0)" }
                } };
                var item = owner.OptionalDependencies.Single();
                Assert.IsTrue(item.IsEnabled);
                Assert.IsFalse(item.IsAvailable);
                Assert.AreEqual("lang.kitopia.plugins.dependency_incomplete", item.StatusKey);
                Assert.AreEqual("lang.kitopia.plugins.reinstall_dependency", item.ActionKey);
                Assert.IsTrue(item.InstallCommand.CanExecute(null));
                foreach (var file in new[] { "avutil-61.dll", "swresample-7.dll", "swscale-10.dll", "avcodec-63.dll",
                             "avformat-63.dll", "avfilter-12.dll", "avdevice-63.dll", "ffmpeg.exe", "ffprobe.exe" })
                    File.WriteAllText(Path.Combine(directory, file), "fixture");
                repair.ValidateApplied();
                // The v1 media requirement is satisfied at inspection time. A different plugin
                // must not be allowed to replace it transitively with an incompatible release.
                var legacy = ScenarioDependencies.Inspect(JsonNode.Parse("""
                    {"Dependencies":{"missing-plugin":"*","kitopiaffmpeg":"*"},"Nodes":[
                      {"ScenarioMethod":{"MethodId":"ffmpeg.compress_images","PluginInfo":{"PluginBaseInfo":{"NameSign":"kitopiaex"}}}}]}
                    """)!.AsObject());
                Assert.IsTrue(legacy.CanRepair);
                Assert.IsFalse(legacy.Issues.Any(issue => issue.Name == service.Name));
                var indirect = new ScenarioRepair(legacy);
                var ranges = indirect.InitialRanges(service.Name);
                ranges["missing-plugin"] = "[2.0.0,)";
                Assert.IsNull(PluginDependencyService.SelectDependencyVersion(["1.0.0", "2.0.0"], ranges.Values));
                var original = installed.PluginBaseInfo;
                installed.PluginBaseInfo = original with { Version = "2.0.0" };
                var incompatible = Assert.ThrowsExactly<ScenarioCompatibilityException>(indirect.ValidateApplied);
                Assert.AreEqual("INCOMPATIBLE", incompatible.Compatibility.Issues.Single(issue => issue.Name == service.Name).Code);
                installed.PluginBaseInfo = original;
                item.Refresh();
                Assert.IsTrue(item.IsAvailable);
                Assert.IsFalse(item.InstallCommand.CanExecute(null));
                File.Delete(Path.Combine(directory, "ffprobe.exe"));
                item.Refresh();
                Assert.IsFalse(item.IsAvailable);
                Assert.IsTrue(item.InstallCommand.CanExecute(null));
            }
            finally
            {
                enabled.Remove("kitopiaffmpeg");
                installedField.SetValue(null, previousInstalled);
                Directory.Delete(directory, recursive: true);
            }
        });
    }

    [TestMethod]
    [DataRow("zh-CN", false)]
    [DataRow("en-US", true)]
    public async Task OptionalDependency_ManagerAndDetail_BadgeOpensPopupWithoutChangingLayout(string language, bool dark)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var previousLanguage = HostLang.Current.Language;
            HostLang.Current.UseLanguage(language);
            var manager = new PluginManagerPageViewModel();
            foreach (var existing in manager.Items) existing.Dispose();
            manager.Items.Clear();
            using var owner = new PluginInfoUiHelper
            {
                PluginBaseInfo = new PluginBaseInfo
                {
                    NameSign = "kitopiaex", Name = "KitopiaEx", Version = "1.0.0",
                    OptionalDependencies = new() { ["kitopiaffmpeg"] = "[1.0.0,2.0.0)" },
                    OptionalDependencyDescriptions = new() { ["kitopiaffmpeg"] = "lang.kitopia.plugins.ffmpeg_features" }
                },
                Description = "Kitopia extensions", AuthorName = "Kitopia", VersionDetails = [],
                Icon = new WriteableBitmap(new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul),
                AuthorAvatar = new WriteableBitmap(new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul)
            };
            manager.Items.Add(owner);
            var window = new Window { Width = 1000, Height = 800,
                RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
            try
            {
                window.Show();
                foreach (Control page in new Control[]
                         {
                             new PluginManagerPage { DataContext = manager },
                             new PluginDetail { DataContext = new PluginDetailViewModel(owner) }
                         })
                {
                    window.Content = page;
                    Dispatcher.UIThread.RunJobs();
                    var badge = page.GetVisualDescendants().OfType<PluginOptionalDependenciesButton>().Single();
                    Assert.IsTrue(badge.IsEffectivelyVisible);
                    Assert.IsTrue(badge.Bounds.Height <= 22);
                    var flyout = (Flyout)badge.Flyout!;
                    Assert.IsFalse(flyout.IsOpen);
                    Assert.IsFalse(page.GetVisualDescendants().OfType<PluginDependencyView>().Any(control => control.IsEffectivelyVisible));
                    Control layout = page is PluginManagerPage
                        ? badge.GetVisualAncestors().OfType<Border>().Single(border => border.Name == "PluginCard") : page;
                    var originalBounds = layout.Bounds;
                    if (page is PluginManagerPage)
                        Assert.IsTrue(originalBounds.Height < page.Bounds.Height / 2, "A single compact plugin must not stretch to fill the viewport.");
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    badge.Focus();
                    window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                    window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsTrue(flyout.IsOpen);
                    Assert.AreEqual(originalBounds, layout.Bounds);
                    var popupContent = (Control)flyout.Content!;
                    var card = popupContent.GetVisualDescendants().OfType<PluginDependencyView>().Single();
                    Assert.IsTrue(card.IsEffectivelyVisible);
                    Assert.AreSame(owner.OptionalDependencies.Single(), card.DataContext);
                    Assert.IsTrue(card.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                        text.Text == HostLang.Get("lang.kitopia.plugins.ffmpeg_features")));
                    var action = card.GetVisualDescendants().OfType<Button>().Single(button =>
                        button.Command == owner.OptionalDependencies[0].InstallCommand);
                    Assert.IsTrue(action.IsEffectivelyVisible);
                    Assert.IsTrue(action.IsEffectivelyEnabled);
                    var popupRoot = TopLevel.GetTopLevel(card)!;
                    Assert.IsTrue(new Rect(popupRoot.ClientSize).Contains(new Rect(action.TranslatePoint(default, popupRoot)!.Value, action.Bounds.Size)), page.GetType().Name);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    flyout.Hide();
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsFalse(flyout.IsOpen);
                    Assert.AreEqual(originalBounds, layout.Bounds);
                    var info = owner.PluginBaseInfo;
                    var withoutDependencies = info;
                    withoutDependencies.OptionalDependencies = [];
                    owner.PluginBaseInfo = withoutDependencies;
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsFalse(badge.IsEffectivelyVisible);
                    owner.PluginBaseInfo = info;
                }
            }
            finally
            {
                try { window.Close(); }
                finally
                {
                    WeakReferenceMessenger.Default.UnregisterAll(manager);
                    HostLang.Current.UseLanguage(previousLanguage);
                }
            }
        });
    }

    [TestMethod]
    [DataRow("zh-CN", false)]
    [DataRow("en-US", true)]
    public async Task DependencyCard_MissingAndDownloading_ShowsFeaturesAndLiveProgress(string language, bool dark)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var previousLanguage = HostLang.Current.Language;
            HostLang.Current.UseLanguage(language);
            using var owner = new PluginInfoUiHelper
            {
                PluginBaseInfo = new PluginBaseInfo
                {
                    NameSign = "optional_ui", Name = "Optional dependency test", Version = "1.0.0",
                    OptionalDependencies = new() { ["optional_" + Guid.NewGuid().ToString("N")] = "[1.0.0,2.0.0)" }
                }
            };
            var info = owner.PluginBaseInfo;
            info.OptionalDependencyDescriptions = new() { [owner.OptionalDependencies[0].NameSign] = "lang.kitopia.plugins.ffmpeg_features" };
            owner.PluginBaseInfo = info;
            Assert.IsTrue(owner.HasOptionalDependencies);
            var item = owner.OptionalDependencies.Single();
            Assert.AreEqual("lang.kitopia.plugins.dependency_missing", item.StatusKey);
            Assert.IsTrue(item.InstallCommand.CanExecute(null));
            var view = new PluginDependencyView { DataContext = item };
            var window = new Window
            {
                Width = 390, Height = 340, Content = new Border { Padding = new Thickness(16), Child = view },
                RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light
            };
            var progress = new PluginDownloadProgress(new PluginBaseInfo { NameSign = item.NameSign }, "1.0.0", 45, 100);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(view.GetVisualDescendants().OfType<TextBlock>()
                    .Any(text => text.Text == HostLang.Get("lang.kitopia.plugins.ffmpeg_features")));
                var action = view.GetVisualDescendants().OfType<Button>().Single(button => button.Command == item.InstallCommand);
                Assert.AreEqual(HostLang.Get("lang.kitopia.plugins.install_dependency"), action.Content);
                Assert.IsTrue(action.IsEffectivelyEnabled);
                PluginManager.ReportDownloadProgress(progress);
                Dispatcher.UIThread.RunJobs();
                var bar = view.GetVisualDescendants().OfType<ProgressBar>().Single();
                Assert.IsTrue(bar.IsEffectivelyVisible);
                Assert.AreEqual(45d, bar.Value);
                Assert.IsFalse(action.IsEffectivelyEnabled);
                Assert.AreEqual("lang.kitopia.plugins.dependency_installing", item.StatusKey);
                PluginManager.ReportDownloadProgress(progress with { TotalBytes = null });
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(bar.IsIndeterminate);
                PluginManager.ReportDownloadProgress(progress with { IsDownloading = false });
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(bar.IsEffectivelyVisible);
                Assert.IsTrue(action.IsEffectivelyEnabled);
                Assert.IsTrue(new Rect(window.ClientSize).Contains(new Rect(action.TranslatePoint(default, window)!.Value, action.Bounds.Size)));
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
            finally
            {
                try { window.Close(); }
                finally
                {
                    PluginManager.ReportDownloadProgress(progress with { IsDownloading = false });
                    HostLang.Current.UseLanguage(previousLanguage);
                }
            }
        });
    }

    [TestMethod]
    public async Task DependencyState_LifecycleChanges_DistinguishesDisabledIncompatibleIncompleteAndReady()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var previousServices = ServiceManager.Services;
            using var services = new ServiceCollection().AddSingleton<IHotKetImpl>(new HotKeyImpl())
                .AddSingleton<IActionRegistry, ActionRegistry>().BuildServiceProvider();
            ServiceManager.Services = services;
            var installed = new PluginLocalInfo
            {
                PluginBaseInfo = new PluginBaseInfo
                {
                    Name = "Dependency fixture", NameSign = "optional_" + Guid.NewGuid().ToString("N"),
                    Version = "1.0.0", Main = "PluginUnload.dll", Dependencies = []
                },
                Path = Path.Combine(AppContext.BaseDirectory, "PluginFixture") + Path.DirectorySeparatorChar,
                FullPath = Path.Combine(AppContext.BaseDirectory, "PluginFixture", "PluginUnload.dll")
            };
            var installedField = typeof(PluginManager).GetField("AllPluginInfos", BindingFlags.NonPublic | BindingFlags.Static)!;
            var previousInstalled = installedField.GetValue(null);
            installedField.SetValue(null, new[] { installed });
            var filesComplete = false;
            using var item = new PluginDependencyViewModel(installed.ToPlgString(), "[1.0.0,2.0.0)", "Description",
                checkAvailability: () => filesComplete);
            try
            {
                Assert.AreEqual("lang.kitopia.disabled", item.StatusKey);
                Assert.AreEqual("lang.kitopia.plugins.enable_dependency", item.ActionKey);
                var info = installed.PluginBaseInfo;
                info.Version = "2.0.0";
                installed.PluginBaseInfo = info;
                WeakReferenceMessenger.Default.Send(new PluginsReloaded());
                Assert.AreEqual("lang.kitopia.plugins.dependency_incompatible", item.StatusKey);
                Assert.AreEqual("lang.kitopia.plugins.install_dependency", item.ActionKey);
                info.Version = "1.0.0";
                installed.PluginBaseInfo = info;
                await PluginManager.EnableOneAsync(installed);
                WeakReferenceMessenger.Default.Send(new PluginsReloaded());
                Assert.AreEqual("lang.kitopia.plugins.dependency_incomplete", item.StatusKey);
                Assert.AreEqual("lang.kitopia.plugins.reinstall_dependency", item.ActionKey);
                Assert.IsTrue(item.CanInstall);
                filesComplete = true;
                WeakReferenceMessenger.Default.Send(new PluginsReloaded());
                Assert.AreEqual("lang.kitopia.plugins.dependency_ready", item.StatusKey);
                Assert.IsFalse(item.InstallCommand.CanExecute(null));
                Assert.IsTrue(await PluginManager.UnloadCoreAsync(installed));
                WeakReferenceMessenger.Default.Send(new PluginsReloaded());
                Assert.IsFalse(item.IsAvailable);
                Assert.AreEqual("lang.kitopia.plugins.enable_dependency", item.ActionKey);
            }
            finally
            {
                try { await PluginManager.UnloadCoreAsync(installed); }
                finally
                {
                    installedField.SetValue(null, previousInstalled);
                    ServiceManager.Services = previousServices;
                }
            }
            return true;
        });
    }

    [TestMethod]
    public async Task DependencyState_IncompatiblePlatform_ReportsIncompatibleAndInstallAction()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var installed = new PluginLocalInfo
            {
                PluginBaseInfo = new PluginBaseInfo
                {
                    Name = "Dependency fixture",
                    NameSign = "incompatible_arch_" + Guid.NewGuid().ToString("N"),
                    Version = "1.0.0",
                    Main = "PluginUnload.dll",
                    Dependencies = []
                },
                Path = Path.Combine(AppContext.BaseDirectory, "PluginFixture") + Path.DirectorySeparatorChar,
                FullPath = Path.Combine(AppContext.BaseDirectory, "PluginFixture", "PluginUnload.dll"),
                IsPlatformCompatible = false
            };
            var installedField = typeof(PluginManager).GetField("AllPluginInfos", BindingFlags.NonPublic | BindingFlags.Static)!;
            var previousInstalled = installedField.GetValue(null);
            installedField.SetValue(null, new[] { installed });
            using var item = new PluginDependencyViewModel(installed.ToPlgString(), "[1.0.0,2.0.0)", "Description");
            try
            {
                Assert.IsFalse(item.IsCompatible);
                Assert.IsFalse(item.IsEnabled);
                Assert.IsTrue(item.CanInstall);
                Assert.AreEqual("lang.kitopia.plugins.dependency_incompatible", item.StatusKey);
                Assert.AreEqual("lang.kitopia.plugins.install_dependency", item.ActionKey);
            }
            finally
            {
                installedField.SetValue(null, previousInstalled);
            }
            return true;
        });
    }
}
