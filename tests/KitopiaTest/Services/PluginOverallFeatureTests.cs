using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Kitopia.Desktop.Features.PluginHost;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class PluginOverallFeatureTests
{
    private sealed class RecordingNavigationService : INavigationService
    {
        public List<string> Calls { get; } = [];
        public List<bool> CallsOnUiThread { get; } = [];
        public string? CurrentPageRoute { get; private set; } = "home";
        public bool CanGoBack => false;
        public event Action<string>? PageNavigated;

        public NavigationResult Navigate(string route, IReadOnlyDictionary<string, object?>? parameters = null)
        {
            Calls.Add($"navigate:{route}");
            CallsOnUiThread.Add(Dispatcher.UIThread.CheckAccess());
            CurrentPageRoute = route;
            PageNavigated?.Invoke(route);
            return NavigationResult.Ok();
        }

        public NavigationResult Open(string route, IReadOnlyDictionary<string, object?>? parameters = null)
        {
            Calls.Add($"open:{route}");
            CallsOnUiThread.Add(Dispatcher.UIThread.CheckAccess());
            return NavigationResult.Ok();
        }

        public NavigationResult GoBack() => NavigationResult.Ok();
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Kitopia.Desktop.App>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia();

    [TestMethod]
    public async Task SettingsAction_FromSearch_NavigatesThenOpensMainWindowOnUiThread()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(PluginOverallFeatureTests));
        var originalServices = ServiceManager.Services;
        var navigation = new RecordingNavigationService();
        using var services = new ServiceCollection()
            .AddSingleton<INavigationService>(navigation)
            .BuildServiceProvider();

        try
        {
            ServiceManager.Services = services;
            await session.Dispatch(async () =>
            {
                var action = KitopiaActions.Create().Single(item => item.Definition.Id == "kitopia/settings");
                await Task.Run(async () => await action.ExecuteAsync(new ActionContext(ActionOrigin.Search)));
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            ServiceManager.Services = originalServices;
        }

        CollectionAssert.AreEqual(new[] { "navigate:settings", "open:window/main" }, navigation.Calls);
        Assert.IsTrue(navigation.CallsOnUiThread.All(onUiThread => onUiThread));
    }

    [TestMethod]
    public async Task SettingsAction_FromScenario_NavigatesWithoutOpeningMainWindow()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(PluginOverallFeatureTests));
        var originalServices = ServiceManager.Services;
        var navigation = new RecordingNavigationService();
        using var services = new ServiceCollection()
            .AddSingleton<INavigationService>(navigation)
            .BuildServiceProvider();

        try
        {
            ServiceManager.Services = services;
            await session.Dispatch(async () =>
            {
                var action = KitopiaActions.Create().Single(item => item.Definition.Id == "kitopia/settings");
                await Task.Run(async () => await action.ExecuteAsync(new ActionContext(ActionOrigin.Scenario)));
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            ServiceManager.Services = originalServices;
        }

        CollectionAssert.AreEqual(new[] { "navigate:settings" }, navigation.Calls);
        Assert.IsTrue(navigation.CallsOnUiThread.All(onUiThread => onUiThread));
    }

    [TestMethod]
    public async Task OpenMainWindow_ShowsAndRestoresWindowWithoutWindowTool()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(PluginOverallFeatureTests));
        var originalServices = ServiceManager.Services;
        using var emptyServices = new ServiceCollection().BuildServiceProvider();

        try
        {
            ServiceManager.Services = emptyServices;
            await session.Dispatch(() =>
            {
                var window = new Window();
                try
                {
                    window.Show();
                    window.WindowState = WindowState.Minimized;
                    window.Hide();

                    var result = new Kitopia.Desktop.Services.NavigationService().ShowMainWindow(window);

                    Assert.IsTrue(result.Success);
                    Assert.IsTrue(window.IsVisible);
                    Assert.AreEqual(WindowState.Normal, window.WindowState);
                }
                finally
                {
                    window.Close();
                }
            }, CancellationToken.None);
        }
        finally
        {
            ServiceManager.Services = originalServices;
        }
    }

    [TestMethod]
    public void BuiltInActions_AreRegisteredWithStableIdsAndMetadata()
    {
        using var services = new ServiceCollection().AddDesktopPluginHost().BuildServiceProvider();
        var registry = services.GetRequiredService<IActionRegistry>();
        string[] ids =
        [
            "kitopia/search", "kitopia/index", "kitopia/window-switcher", "kitopia/window-topmost",
            "kitopia/mouse-quick", "kitopia/screenshot", "kitopia/ocr", "kitopia/file-locksmith",
            "kitopia/lan-file-share", "kitopia/index-add", "kitopia/device-chat", "kitopia/scenario",
            "kitopia/hotkey", "kitopia/market", "kitopia/plugin", "kitopia/onnx", "kitopia/index-status",
            "kitopia/settings"
        ];
        var screenCaptureActionIds = registry.GetActions(ActionSurface.ScreenCapture)
            .Select(action => action.Definition.Id).ToArray();
        Assert.IsFalse(screenCaptureActionIds.Contains("kitopia/screenshot"));
        Assert.IsTrue(screenCaptureActionIds.Contains("kitopia/ocr"));

        foreach (var id in ids)
        {
            var definition = registry.Find(id)!.Definition;
            Assert.IsFalse(string.IsNullOrWhiteSpace(definition.Name));
            Assert.IsFalse(string.IsNullOrWhiteSpace(definition.Description));
            Assert.IsFalse(string.IsNullOrWhiteSpace(definition.Category));
            Assert.IsTrue(definition.IconSymbol > 0);
            Assert.AreNotEqual(ActionSurface.None, definition.Surfaces);
        }
    }
}
