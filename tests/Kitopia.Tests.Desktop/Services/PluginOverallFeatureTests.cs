using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Kitopia.Desktop.Features.PluginHost;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.MQTT;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.ViewModel.Pages;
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

    [TestMethod]
    public async Task CompanionUrl_OpensContextMenuSettingsOnUiThread_WhileOrdinaryStartupStaysHidden()
    {
        var navigation = new RecordingNavigationService();
        using var services = new ServiceCollection().AddSingleton<INavigationService>(navigation).BuildServiceProvider();
        await HeadlessTest.RunAsync(async () =>
        {
            ServiceManager.Services = services;
            await MqttManager.ProcessLocalArgs([]);
            Assert.IsEmpty(navigation.Calls);
            await Task.Run(() => MqttManager.ProcessLocalArgs(["kitopiaurl://repeatstartup?value=explorer-menu"]));
            CollectionAssert.AreEqual(new[] { "navigate:settings/field/checkKitopiaCompanion", "open:window/main" }, navigation.Calls);
            Assert.IsTrue(navigation.CallsOnUiThread.All(onUiThread => onUiThread));
            return true;
        });
    }

    [TestMethod]
    public async Task SettingsAction_FromSearch_NavigatesThenOpensMainWindowOnUiThread()
    {
        var navigation = new RecordingNavigationService();
        using var services = new ServiceCollection()
            .AddSingleton<INavigationService>(navigation)
            .BuildServiceProvider();

        await HeadlessTest.RunAsync(async () =>
        {
            var action = KitopiaActions.Create(services).Single(item => item.Definition.Id == "kitopia/settings");
            await Task.Run(async () => await action.ExecuteAsync(new ActionContext(ActionOrigin.Search)));
            return true;
        });

        CollectionAssert.AreEqual(new[] { "navigate:settings", "open:window/main" }, navigation.Calls);
        Assert.IsTrue(navigation.CallsOnUiThread.All(onUiThread => onUiThread));
    }

    [TestMethod]
    public async Task SettingsAction_FromScenario_NavigatesWithoutOpeningMainWindow()
    {
        var navigation = new RecordingNavigationService();
        using var services = new ServiceCollection()
            .AddSingleton<INavigationService>(navigation)
            .BuildServiceProvider();

        await HeadlessTest.RunAsync(async () =>
        {
            var action = KitopiaActions.Create(services).Single(item => item.Definition.Id == "kitopia/settings");
            await Task.Run(async () => await action.ExecuteAsync(new ActionContext(ActionOrigin.Scenario)));
            return true;
        });

        CollectionAssert.AreEqual(new[] { "navigate:settings" }, navigation.Calls);
        Assert.IsTrue(navigation.CallsOnUiThread.All(onUiThread => onUiThread));
    }

    [TestMethod]
    public async Task OpenMainWindow_ShowsAndRestoresWindowWithoutWindowTool()
    {
        var originalServices = ServiceManager.Services;
        using var emptyServices = new ServiceCollection().BuildServiceProvider();

        try
        {
            ServiceManager.Services = emptyServices;
            await HeadlessTest.RunAsync(() =>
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
            });
        }
        finally
        {
            ServiceManager.Services = originalServices;
        }
    }

    [TestMethod]
    public async Task BuiltInActions_WithoutPlatformServices_AreUnavailableBeforeInteraction()
    {
        using var services = new ServiceCollection().AddDesktopPluginHost()
            .AddSingleton<IScreenCaptureWindow>(_ => throw new AssertFailedException("Must not create a window without a capture manager."))
            .BuildServiceProvider();
        var registry = services.GetRequiredService<IActionRegistry>();
        var home = new HomePageViewModel(registry);
        var visible = home.ActionCategories.SelectMany(category => category.Actions).Select(action => action.Definition.Id).ToArray();
        CollectionAssert.Contains(visible, "kitopia/settings");
        foreach (var id in new[] { "kitopia/hotkey", "kitopia/screenshot", "kitopia/ocr", "kitopia/window-topmost", "kitopia/lan-file-share" })
        {
            var action = registry.Find(id)!;
            var context = new ActionContext(ActionOrigin.Search, query: id);
            Assert.IsFalse(action.GetAvailability(context).IsAvailable, id);
            Assert.IsEmpty(action.GetSuggestions(context).ToArray(), id);
            CollectionAssert.DoesNotContain(visible, id);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => registry.ExecuteAsync(id, context).AsTask());
        }
    }

    [TestMethod]
    public void BuiltInActions_AreRegisteredWithStableIdsAndMetadata()
    {
        using var services = new ServiceCollection().AddDesktopPluginHost().BuildServiceProvider();
        var registry = services.GetRequiredService<IActionRegistry>();
        string[] ids =
        [
            "kitopia/search/path", "kitopia/search/math", "kitopia/search/command", "kitopia/search/url",
            "kitopia/search", "kitopia/index", "kitopia/window-switcher", "kitopia/window-topmost",
            "kitopia/mouse-quick", "kitopia/screenshot", "kitopia/ocr", "kitopia/file-locksmith",
            "kitopia/lan-file-share", "kitopia/index-add", "kitopia/device-chat", "kitopia/scenario",
            "kitopia/hotkey", "kitopia/market", "kitopia/downloads", "kitopia/plugin", "kitopia/onnx", "kitopia/index-status",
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
