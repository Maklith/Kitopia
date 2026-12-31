using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Pages;
using Kitopia.Desktop.Startup;
using Kitopia.Desktop.Windows;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class NavigationWindowsTests
{
    public TestContext TestContext { get; set; } = null!;

    [STATestMethod]
    [TestCategory("WindowsIntegration")]
    public void SwitchPages_MeasureThroughLayoutAndNextFrame()
    {
        if (Environment.GetEnvironmentVariable("KITOPIA_RUN_WINDOWS_UI_TESTS") != "1")
            Assert.Inconclusive("Run NavigationWindowsTests in a separate process with KITOPIA_RUN_WINDOWS_UI_TESTS=1.");

        AppBuilder.Configure<Kitopia.Desktop.App>().UsePlatformDetect().With(Kitopia.Desktop.Program.DesktopFonts).SetupWithoutStarting();
        var originalServices = ServiceManager.Services;
        var originalConfigs = ConfigManger.Configs;
        var services = new ServiceCollection().AddDesktopCoreServices().AddDesktopSearchAndAiServices()
            .AddDesktopDeviceCommunication().AddDesktopUiAndScenarios().AddDesktopPlatformServices().BuildServiceProvider();
        try
        {
            ServiceManager.Services = services;
            var config = new KitopiaConfig { Name = "KitopiaConfig", hasCompletedFirstRunSetup = true };
            config.BeforeLoad();
            ConfigManger.Configs = new() { [config.Name] = config };
            var main = services.GetRequiredService<MainWindow>();
            var navigation = services.GetRequiredService<INavigationService>();
            main.CancelFirstAutoHide();
            main.WindowState = WindowState.Normal;
            var host = main.FindControl<ContentPresenter>("PageContentHost")!;
            try
            {
                main.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.IsInstanceOfType<HomePage>(host.Child);
                // Keep cold and repeated switches separate. RequestAnimationFrame is a UI callback, not GPU presentation.
                for (var round = 0; round < 10; ++round)
                foreach (var route in new[] { "downloads", "scenario", "hotkey", "home", "settings", "home" })
                {
                    var frame = new DispatcherFrame();
                    using var timeout = DispatcherTimer.RunOnce(() => frame.Continue = false, TimeSpan.FromSeconds(8));
                    double child = 0, attached = 0, layout = 0, next = 0;
                    var watch = Stopwatch.StartNew();
                    void OnChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
                    {
                        if (e.Property == ContentPresenter.ChildProperty && host.Child != null)
                            child = watch.Elapsed.TotalMilliseconds;
                        if (e.Property != ContentPresenter.ContentProperty) return;
                        attached = watch.Elapsed.TotalMilliseconds;
                        Dispatcher.UIThread.Post(() =>
                        {
                            layout = watch.Elapsed.TotalMilliseconds;
                            main.RequestAnimationFrame(_ =>
                            {
                                next = watch.Elapsed.TotalMilliseconds;
                                frame.Continue = false;
                            });
                        }, DispatcherPriority.Loaded);
                    }
                    host.PropertyChanged += OnChanged;
                    var initial = GC.GetAllocatedBytesForCurrentThread();
                    navigation.Navigate(route);
                    var command = watch.Elapsed.TotalMilliseconds;
                    Dispatcher.UIThread.PushFrame(frame);
                    host.PropertyChanged -= OnChanged;
                    var kb = (GC.GetAllocatedBytesForCurrentThread() - initial) / 1024;
                    Assert.IsTrue(next > 0, $"{route} did not present a page");
                    Assert.IsTrue(host.Child?.IsLoaded);
                    Assert.IsTrue(route switch
                    {
                        "home" => host.Child is HomePage,
                        "settings" => host.Child is SettingPage,
                        "downloads" => host.Child is DownloadCenterPage,
                        "scenario" => host.Child is CustomScenariosManagerPage,
                        "hotkey" => host.Child is HotKeyManagerPage,
                        _ => false
                    }, $"Expected {route}, got {host.Child?.GetType().Name}");
                    TestContext.WriteLine($"nav {round} {route} command={command:F2} child={child:F2} attach={attached:F2} layout={layout:F2} frame={next:F2} kb={kb} visuals={host.GetVisualDescendants().Count()}");
                    if (round == 0 && host.Child is SettingPage settings)
                    {
                        var list = settings.FindControl<ItemsControl>("Categories")!;
                        Assert.IsTrue(list.GetRealizedContainers().Any());
                        Assert.IsLessThan(list.ItemCount, list.GetRealizedContainers().Count());
                        TestContext.WriteLine($"viewport={settings.FindControl<ScrollViewer>("SettingsScrollViewer")!.Viewport}");
                        foreach (var card in list.GetRealizedContainers())
                            TestContext.WriteLine($"category {list.IndexFromContainer(card)} {card.Bounds} visuals={card.GetVisualDescendants().Count()}");
                    }
                }
            }
            finally
            {
                main.Closing += (_, args) => args.Cancel = false;
                main.Close();
            }
        }
        finally
        {
            ServiceManager.Services = originalServices;
            ConfigManger.Configs = originalConfigs;
            services.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
