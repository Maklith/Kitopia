using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using CpuArchitecture = System.Runtime.InteropServices.Architecture;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.LogicalTree;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.Utils;
using SkiaSharp;
using Kitopia.Desktop.Controls.SettingsExpander;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.PluginHost;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Search.ViewModels;
using Kitopia.Desktop.Platform.Linux;
using Kitopia.Desktop.Features.Services.Account;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.ViewModel.Account;
using Kitopia.Desktop.Features.ViewModel.Main;
using Kitopia.Desktop.Pages;
using Kitopia.Desktop.Services;
using Kitopia.Desktop.Startup;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class DesktopDependencyInjectionTests
{
    private sealed class RecordingContextMenuConfiger : IExplorerContextMenuConfiger
    {
        public List<ContextMenuItem> LastItems { get; } = [];
        public bool FailWrites { get; set; }

        public bool OverwriteMenuItems(List<ContextMenuItem> contextMenuItems)
        {
            if (FailWrites) return false;
            LastItems.Clear();
            LastItems.AddRange(contextMenuItems);
            return true;
        }

        public bool AddMenuItem(ContextMenuItem contextMenuItem) => true;

        public bool RemoveMenuItem(string title) => true;

        public bool RemoveMenuItem(ContextMenuItem contextMenuItem) => true;

        public List<ContextMenuItem> GetAllMenuItems() => LastItems;
    }

    private sealed class FakeAction(string id, ActionSurface surfaces) : IAction
    {
        public ActionDefinition Definition { get; } = new()
        {
            Id = id,
            Name = id,
            Description = id,
            Category = "Test",
            IconSymbol = 0xe000,
            Order = 1,
            Surfaces = surfaces
        };

        public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    [TestMethod]
    public Task WindowOwners_TrayDefersNavigationAndClosedPreviewsLeaveRootProvider() =>
        HeadlessTest.RunAsync(() =>
        {
            ConfigManger.Configs = new Dictionary<string, ConfigBase>
            {
                ["KitopiaConfig"] = new KitopiaConfig { hasCompletedFirstRunSetup = true }
            };
            using var services = new ServiceCollection().AddDesktopCoreServices().AddDesktopSearchAndAiServices()
                .AddDesktopDeviceCommunication().AddDesktopUiAndScenarios().AddDesktopPlatformServices().BuildServiceProvider();
            ServiceManager.Services = services;
            var main = services.GetRequiredService<Kitopia.Desktop.Windows.MainWindow>();
            Ursa.Controls.OverlayDialogHost overlay;
            try
            {
                var activationRequests = new List<bool>();
                main.Opened += (_, _) => activationRequests.Add(main.ShowActivated);
                main.Show();
                Assert.IsTrue(main.ShowActivated, "Tray startup must restore the activation setting.");
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(main.IsVisible);
                Assert.IsNull(main.DataContext);
                var host = main.FindControl<ContentPresenter>("PageContentHost")!;
                Assert.IsNull(host.Child);
                var titleIcon = main.FindControl<Image>("WindowIcon")!.Source;
                Assert.IsInstanceOfType<Bitmap>(titleIcon);
                Assert.IsTrue(((Bitmap)titleIcon).PixelSize is { Width: > 0 and <= 256, Height: > 0 and <= 256 },
                    "A tray-resident title bar should not decode the full-size artwork.");
                main.Show();
                CollectionAssert.AreEqual(new[] { false, true }, activationRequests,
                    "Only the initial minimized tray window should open without activation.");
                main.WindowState = WindowState.Normal;
                var navigation = services.GetRequiredService<MainWindowViewModel>();
                Assert.AreSame(navigation, main.DataContext);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.IsInstanceOfType<HomePage>(host.Child);
                navigation.MenuItems.Single(item => item.Key == "downloads").ActivateCommand.Execute(null);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.IsInstanceOfType<DownloadCenterPage>(host.Child);
                main.Hide();
                main.Show();
                navigation.MenuItems.Single(item => item.Key == "home").ActivateCommand.Execute(null);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.IsInstanceOfType<HomePage>(host.Child);
                overlay = main.GetVisualDescendants().OfType<Ursa.Controls.OverlayDialogHost>()
                    .Single(control => control.HostId == "LocalHost");
                main.Hide();

                var model = OpenPreview(services);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                GC.Collect();
                Assert.IsFalse(model.IsAlive, "Root DI must not own a closed window's transient model.");
                GC.KeepAlive(services);
            }
            finally
            {
                // MainWindow normally cancels closing to hide in the tray, leaving Ursa's LocalHost registered.
                main.Closing += (_, args) => args.Cancel = false;
                main.Close();
            }
            Assert.IsFalse(overlay.IsAttachedToVisualTree(), "LocalHost must detach before the next headless test.");

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            static WeakReference OpenPreview(IServiceProvider services)
            {
                var preview = services.GetRequiredService<Kitopia.Desktop.Windows.MouseQuickWindow>();
                var reference = new WeakReference(preview.DataContext);
                Assert.IsInstanceOfType<MouseQuickWindowViewModel>(preview.DataContext);
                preview.Show();
                preview.Close();
                return reference;
            }
        });

    [TestMethod]
    public void RequiredServices_ThrowsUntilBound_ThenReturnsBoundProvider()
    {
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection().BuildServiceProvider();
        try
        {
            ServiceManager.Services = null;
            Assert.ThrowsExactly<InvalidOperationException>(() => _ = ServiceManager.RequiredServices);

            ServiceManager.Services = services;
            Assert.AreSame(services, ServiceManager.RequiredServices);
        }
        finally
        {
            ServiceManager.Services = originalServices;
        }
    }

    [TestMethod]
    public void DesktopServiceRegistrations_ResolveRefactoredServices_WithoutGlobalServiceManager()
    {
        var originalServices = ServiceManager.Services;
        ServiceManager.Services = null;
        try
        {
            using var services = new ServiceCollection()
                .AddDesktopCoreServices()
                .AddDesktopSearchAndAiServices()
                .AddDesktopDeviceCommunication()
                .AddDesktopUiAndScenarios()
                .AddDesktopPlatformServices()
                .BuildServiceProvider();

            Assert.IsNotNull(services.GetRequiredService<IApplicationIndexer>());
            Assert.AreEqual(RuntimeInformation.ProcessArchitecture is CpuArchitecture.X64 or CpuArchitecture.X86,
                services.GetService<IEverythingService>() is not null);
            Assert.IsNotNull(services.GetRequiredService<IActionRegistry>());
            Assert.IsNotNull(services.GetRequiredService<INavigationService>());
            Assert.IsNotNull(services.GetRequiredService<ITaskEditorOpenService>());
            Assert.IsNotNull(services.GetRequiredService<ISearchItemChooseService>());
            Assert.IsNotNull(services.GetRequiredService<ISearchWindowService>());
            Assert.IsNotNull(services.GetRequiredService<IMouseQuickWindowService>());
            Assert.IsNotNull(services.GetRequiredService<IScreenCaptureWindow>());
            Assert.IsNotNull(services.GetRequiredService<IScenarioUploadService>());
            var mainViewModel = services.GetRequiredService<MainWindowViewModel>();
            Assert.IsNotNull(mainViewModel);
            var scenarioMenuItem = mainViewModel.MenuItems.Single(item => item.Key == "scenario");
            scenarioMenuItem.ActivateCommand.Execute(null);
            Assert.IsTrue(scenarioMenuItem.IsSelected);
            Assert.AreEqual("scenario", services.GetRequiredService<INavigationService>().CurrentPageRoute);
        }
        finally
        {
            ServiceManager.Services = originalServices;
        }
    }

    [TestMethod]
    public Task LinuxServices_ResolveStartupAndSearchWithoutWindowsIntegrations() => HeadlessTest.RunAsync(async () =>
    {
        ReactiveUI.Builder.RxAppBuilder.CreateReactiveUIBuilder().WithPlatformServices().BuildApp();
        ConfigManger.Configs = new Dictionary<string, ConfigBase>
        {
            ["KitopiaConfig"] = new KitopiaConfig { Name = "KitopiaConfig", everythingSearchPrefix = "@", enableSemanticSearch = false }
        };
        await using var services = new ServiceCollection()
            .AddDesktopCoreServices().AddDesktopSearchAndAiServices().AddDesktopDeviceCommunication()
            .AddDesktopUiAndScenarios().AddLinuxDesktopServices().BuildServiceProvider();
        Assert.IsNull(services.GetService<IApplicationService>());
        Assert.IsNull(services.GetService<IHotKetImpl>());
        Assert.IsNull(services.GetService<IApplicationIndexer>());
        Assert.IsNull(services.GetService<IAppToolService>());
        Assert.IsNull(services.GetService<IEverythingService>());
        Assert.IsInstanceOfType<ClipboardLinux>(services.GetRequiredService<IClipboardService>());
        Assert.IsNotNull(services.GetRequiredService<MainWindowViewModel>());
        Assert.IsNotNull(services.GetRequiredService<IIndexMaintenanceService>());
        var registry = services.GetRequiredService<IActionRegistry>();
        foreach (var id in new[] { "kitopia/screenshot", "kitopia/hotkey", "kitopia/window-switcher" })
            Assert.IsFalse(registry.Find(id)!.GetAvailability(new ActionContext(ActionOrigin.Home)).IsAvailable, id);
        var runner = services.GetRequiredService<DesktopStartupRunner>();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => registry.ExecuteAsync("missing/action",
            new ActionContext(ActionOrigin.Explorer)).AsTask());
        await runner.DispatchStartupRequestAsync(["-action-id:missing/action"]);
        Assert.IsFalse(services.GetRequiredService<IDesktopLifetime>().Stopping.IsCancellationRequested);
        var search = services.GetRequiredService<SearchWindowViewModel>();
        Assert.AreSame(search, services.GetRequiredService<ISearchFeatureService>());
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(search.SupportsEverything);
        search.FilePreview.Dispose();
    });

    [TestMethod]
    public async Task StopServices_ConfigFailure_DoesNotSkipNotificationShutdown()
    {
        var participant = new ShutdownParticipant();
        using var services = new ServiceCollection().AddSingleton<IConfigService>(participant)
            .AddSingleton<INotificationLifecycle>(participant).BuildServiceProvider();
        var lifetime = new DesktopLifetime(services);
        await lifetime.StopServicesAsync();
        Assert.IsTrue(lifetime.Stopping.IsCancellationRequested);
        CollectionAssert.AreEqual(new[] { "save", "shutdown" }, participant.Calls);
    }

    private sealed class ShutdownParticipant : IConfigService, INotificationLifecycle
    {
        public List<string> Calls { get; } = [];
        public void Save()
        {
            Calls.Add("save");
            throw new IOException("Write failed");
        }
        public void Initialize() { }
        public void Shutdown() => Calls.Add("shutdown");
    }

    [TestMethod]
    public void InitializeContextMenu_WithInjectedDependencies_DoesNotRequireServiceManager()
    {
        var originalServices = ServiceManager.Services;
        ServiceManager.Services = null;
        try
        {
            using var provider = new ServiceCollection().BuildServiceProvider();
            var registry = new ActionRegistry(provider);
            using var registration = registry.Register(new FakeAction("test/explorer", ActionSurface.Explorer));
            var configer = new RecordingContextMenuConfiger();

            PluginOverall.InitializeContextMenu(registry, configer);

            Assert.AreEqual(1, configer.LastItems.Count);
            StringAssert.Contains(configer.LastItems[0].Arguments, "test/explorer");
        }
        finally
        {
            ServiceManager.Services = originalServices;
        }
    }

    [TestMethod]
    public void ExplorerMenu_ScenarioUsesVersionedIconAndFallsBackWhenInvalid()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var scenario = new Kitopia.Desktop.Features.CustomScenario.CustomScenario
            { Name = "Menu test", ActionSurfaces = ActionSurface.Explorer };
        var source = KitopiaPaths.GetCustomScenarioIconPath(scenario.Uuid);
        var registry = new ActionRegistry(services);
        var menu = new RecordingContextMenuConfiger();
        using var registration = registry.Register(scenario);
        try
        {
            File.WriteAllText(source, "invalid image");
            PluginOverall.InitializeContextMenu(registry, menu);
            var fallback = menu.LastItems.Single().Command;
            Assert.AreEqual(fallback, menu.LastItems.Single().Icon);
            WriteImage(source, SKColors.Blue);
            PluginOverall.UpdateContextMenu(registry, menu);
            var first = menu.LastItems.Single().Icon;
            Assert.AreEqual(".ico", Path.GetExtension(first));
            using var decoded = SKBitmap.Decode(first);
            Assert.AreEqual(SKColors.Blue, decoded.GetPixel(64, 64));
            Assert.AreEqual(0, decoded.GetPixel(64, 0).Alpha);
            WriteImage(source, SKColors.Red);
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(1));
            menu.FailWrites = true;
            PluginOverall.UpdateContextMenu(registry, menu);
            Assert.AreEqual(first, menu.LastItems.Single().Icon);
            Assert.IsTrue(File.Exists(first), "Failed export must preserve the previously published icon.");
            menu.FailWrites = false;
            PluginOverall.UpdateContextMenu(registry, menu);
            Assert.AreNotEqual(first, menu.LastItems.Single().Icon);
            Assert.IsFalse(File.Exists(first));
            using var changed = SKBitmap.Decode(menu.LastItems.Single().Icon);
            Assert.AreEqual(SKColors.Red, changed.GetPixel(64, 64));
            File.Delete(source);
            PluginOverall.UpdateContextMenu(registry, menu);
            Assert.AreEqual(fallback, menu.LastItems.Single().Icon);
        }
        finally
        {
            File.Delete(source);
            var folder = Path.Combine(KitopiaPaths.AppRoot, "ScenarioMenuIcons");
            if (Directory.Exists(folder))
                foreach (var file in Directory.GetFiles(folder, scenario.Uuid + ".*.ico")) File.Delete(file);
        }
    }

    private static void WriteImage(string path, SKColor color)
    {
        using var bitmap = new SKBitmap(40, 20);
        bitmap.Erase(color);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, png.AsSpan());
    }

    [TestMethod]
    public async Task CompanionSettings_ReuseVisibilityAndRestoreCategoryOnRepeatedNavigation()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var directory = Directory.CreateTempSubdirectory();
            using var cleanup = System.Reactive.Disposables.Disposable.Create(() => directory.Delete(true));
            var path = Path.Combine(directory.FullName, "ContextMenuSettings.json");
            File.WriteAllText(path, """{"Visibility":{"Hidden":false,"Disabled plugin":false}}""");
            var menu = new RecordingContextMenuConfiger();
            menu.OverwriteMenuItems([new() { Title = "Hidden" }, new() { Title = "New" }, new() { Title = "New" }]);
            var settings = new ExplorerMenuSettings(menu, directory.FullName, () => Assert.Fail());
            var source = Path.Combine(directory.FullName, "image.png");
            WriteImage(source, SKColors.Blue);
            var custom = settings.SetIcon("Hidden", source);
            File.WriteAllText(source, "invalid image");
            Assert.Throws<InvalidDataException>(() => settings.SetIcon("Hidden", source));
            Assert.AreEqual(custom, settings.Load().Single(item => item.Title == "Hidden").CustomIcon);
            using var services = new ServiceCollection().AddSingleton<AccountCardViewModel>()
                .AddTransient<IExplorerContextMenuService, Kitopia.Desktop.Platform.Windows.ExplorerContextMenuService>()
                .AddSingleton<IAccountService, AccountService>().AddSingleton(settings).AddSingleton<SettingPage>()
                .BuildServiceProvider();
            ServiceManager.Services = services;
            ConfigManger.Configs = new Dictionary<string, ConfigBase>
            {
                ["KitopiaConfig"] = new KitopiaConfig { Name = "KitopiaConfig", checkKitopiaCompanion = false }
            };
            var page = services.GetRequiredService<SettingPage>();
            var window = new Window { Content = page, Width = 1100, Height = 760 };
            try
            {
                var navigation = new NavigationService();
                const string route = "settings/field/checkKitopiaCompanion";
                navigation.Navigate(route);
                page.LoadAllConfigs(nameof(KitopiaConfig.checkKitopiaCompanion));
                window.Show();
                SettingsExpander Group() => page.GetLogicalDescendants().OfType<SettingsExpander>()
                    .Single(group => group.Items.OfType<SettingsExpanderItem>().Any(row => Equals(row.Content, "Hidden")));
                SettingsExpanderItem Row(string title) => Group().Items.OfType<SettingsExpanderItem>()
                    .Single(row => Equals(row.Content, title));
                ToggleSwitch Toggle(string title) => ((StackPanel)Row(title).Footer!).Children.OfType<ToggleSwitch>().Single();
                Assert.IsFalse(Group().IsExpanded);
                Assert.IsFalse(page.GetLogicalDescendants().OfType<SettingsExpander>()
                    .Any(row => Equals(row.Header, Lang.Get("lang.kitopia.check_companion_installation"))));
                Assert.AreEqual(2, Group().ItemCount);
                Group().IsExpanded = true;
                window.UpdateLayout();
                Assert.IsTrue(Row("Hidden").IsEffectivelyVisible);
                var preview = Row("Hidden").IconSource as Image;
                Assert.IsNotNull(preview);
                Assert.IsTrue(preview.IsEffectivelyVisible);
                var previewBitmap = preview.Source as Bitmap;
                Assert.IsNotNull(previewBitmap);
                Assert.AreEqual(128, previewBitmap.PixelSize.Width);
                var reset = (Button)((StackPanel)Row("Hidden").Footer!).Children[1];
                Assert.IsTrue(reset.IsEnabled);
                reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsFalse(reset.IsEnabled);
                Assert.IsFalse(File.Exists(custom));
                Assert.IsNotNull(preview.Source);
                var hidden = Toggle("Hidden");
                Assert.IsFalse(hidden.IsChecked);
                Assert.IsTrue(Toggle("New").IsChecked);
                hidden.IsChecked = true;
                Assert.IsTrue(settings.Load().Single(item => item.Title == "Hidden").Visible);
                var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
                Assert.IsFalse(saved["Visibility"]!["Disabled plugin"]!.GetValue<bool>());
                var search = page.FindControl<TextBox>("SearchBox")!;
                Group().IsExpanded = false;
                search.Text = "Hidden";
                Assert.IsTrue(Group().IsExpanded);
                Assert.IsTrue(Row("Hidden").IsVisible);
                Assert.IsFalse(Row("New").IsVisible);
                search.Text = string.Empty;
                Assert.IsFalse(Group().IsExpanded);
                search.Text = "unmatched-query";
                Assert.IsFalse(Row("Hidden").IsVisible);
                navigation.Navigate(route);
                Group().IsExpanded = true;
                window.UpdateLayout();
                Assert.IsTrue(Row("Hidden").IsEffectivelyVisible);
                Assert.IsTrue(Toggle("Hidden").IsChecked);
                File.WriteAllText(path, "invalid json");
                var retry = Toggle("Hidden");
                retry.IsChecked = false;
                Assert.IsTrue(retry.IsChecked);
                Assert.IsFalse(string.IsNullOrEmpty(Row("Hidden").Description));
                Assert.AreEqual("invalid json", File.ReadAllText(path));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task CompanionSettings_WhenNotInstalled_ShowsInstallActionWithoutStartupCheckToggle()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var installClicks = 0;
            var menu = new RecordingContextMenuConfiger();
            var settings = new ExplorerMenuSettings(menu, localState: null, () => installClicks++);
            using var services = new ServiceCollection().AddSingleton<AccountCardViewModel>()
                .AddTransient<IExplorerContextMenuService, FailingExplorerContextMenuService>()
                .AddSingleton<IAccountService, AccountService>().AddSingleton(settings).AddSingleton<SettingPage>()
                .BuildServiceProvider();
            ServiceManager.Services = services;
            ConfigManger.Configs = new Dictionary<string, ConfigBase>
            {
                ["KitopiaConfig"] = new KitopiaConfig { Name = "KitopiaConfig", checkKitopiaCompanion = true }
            };
            var page = services.GetRequiredService<SettingPage>();
            var window = new Window { Content = page, Width = 1100, Height = 760 };
            try
            {
                page.LoadAllConfigs(nameof(KitopiaConfig.checkKitopiaCompanion));
                window.Show();
                var rows = page.GetLogicalDescendants().OfType<SettingsExpander>().ToArray();
                Assert.IsFalse(rows.Any(row => Equals(row.Header, Lang.Get("lang.kitopia.check_companion_installation"))));
                var installRow = rows.Single(row => Equals(row.Header, Lang.Get("lang.kitopia.install_kitopia_companion")));
                Assert.IsTrue(installRow.IsEffectivelyVisible);
                var button = (Button)installRow.Footer!;
                Assert.AreEqual(Lang.Get("lang.kitopia.install_companion"), button.Content);
                Assert.IsTrue(button.Command!.CanExecute(null));
                button.Command.Execute(null);
                Assert.AreEqual(1, installClicks);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task DesktopStartupRunner_ApplyDeferredSystemIntegrations_DoesNotCheckCompanion()
    {
        var originalConfigs = ConfigManger.Configs;
        ConfigManger.Configs = new Dictionary<string, ConfigBase>
        {
            ["KitopiaConfig"] = new KitopiaConfig { Name = "KitopiaConfig", checkKitopiaCompanion = true }
        };
        using var services = new ServiceCollection()
            .AddSingleton<IExplorerContextMenuService, FailingExplorerContextMenuService>()
            .AddSingleton<IDesktopLifetime>(new NoopDesktopLifetime())
            .BuildServiceProvider();
        try
        {
            var runner = new DesktopStartupRunner(services, Serilog.Log.Logger, services.GetRequiredService<IDesktopLifetime>());
            var method = typeof(DesktopStartupRunner).GetMethod("ApplyDeferredSystemIntegrationsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)method.Invoke(runner, null)!;
        }
        finally
        {
            ConfigManger.Configs = originalConfigs;
        }
    }

    private sealed class FailingExplorerContextMenuService : IExplorerContextMenuService
    {
        public Task<bool> RegisterAsync() => throw new AssertFailedException("Startup must not check or notify about Kitopia Companion.");
        public Task<bool> UnregisterAsync() => Task.FromResult(false);
    }

    private sealed class NoopDesktopLifetime : IDesktopLifetime
    {
        public CancellationToken Stopping => CancellationToken.None;
        public Task ExitAsync(int exitCode = 0) => Task.CompletedTask;
        public Task RestartAsync() => Task.CompletedTask;
    }

    [TestMethod]
    public void AssemblyLoadContextH_UsesInjectedDependencyContextResolver()
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "PluginFixture", "PluginUnload.dll");
        Assert.IsTrue(File.Exists(fixturePath), $"Missing fixture assembly at {fixturePath}");

        var resolvedKeys = new List<string>();
        var dependencyContext = new AssemblyLoadContextH(fixturePath, "dep-ctx-test", new Dictionary<string, string>());
        var consumerContext = new AssemblyLoadContextH(
            fixturePath,
            "consumer-ctx-test",
            new Dictionary<string, string> { ["dep-plugin"] = "1.0.0" },
            key =>
            {
                resolvedKeys.Add(key);
                return key == "dep-plugin" ? dependencyContext : null;
            });

        try
        {
            var depAssemblyName = dependencyContext.Assembly.GetName().Name!;
            var loadMethod = typeof(AssemblyLoadContextH).GetMethod("Load", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var resolved = (Assembly?)loadMethod.Invoke(consumerContext, [new AssemblyName(depAssemblyName)]);

            Assert.AreSame(dependencyContext.Assembly, resolved);
            CollectionAssert.Contains(resolvedKeys, "dep-plugin");
        }
        finally
        {
            dependencyContext.Unload();
            consumerContext.Unload();
        }
    }
}
