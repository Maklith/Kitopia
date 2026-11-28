using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Abstractions.FileSystem;
using Kitopia.Desktop.Features.QuickMenu;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.HotKey;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Desktop.Services;
using Kitopia.Desktop.ViewModels;
using Kitopia.Desktop.Windows;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;
using SharpHook;
using Vanara.PInvoke;
using MouseButton = Avalonia.Input.MouseButton;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class QuickMenuTests
{
    public TestContext TestContext { get; set; } = null!;

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Kitopia.Desktop.App>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia();

    [TestMethod]
    public void Config_LayoutAndShortcutRoundTrip_WithoutChangingExplorerPreview()
    {
        var config = JsonSerializer.Deserialize<KitopiaConfig>("{}", ConfigManger.DefaultOptions)!;
        Assert.IsFalse(config.quickMenuHotKey.IsEnabled);
        Assert.IsFalse(config.quickMenuHotKey.AllowInFullScreen);
        Assert.AreEqual(HotKeyType.Mouse, config.quickMenuHotKey.Type);
        Assert.AreEqual(MouseHotKeyTrigger.Hold, config.quickMenuHotKey.MouseTrigger);
        Assert.AreEqual((ushort)MouseHookType.MiddleButton, config.quickMenuHotKey.MouseButton);
        CollectionAssert.AreEqual(new[] { "explorer" }, config.quickMenuHotKey.ProcessNames);
        Assert.AreEqual(HotKeyProcessScope.Include, config.quickMenuHotKey.ProcessScope);
        Assert.AreEqual(EKey.空格, config.mouseHotkey.SelectKey);
        Assert.AreEqual(HotKeyProcessScope.Include, config.mouseHotkey.ProcessScope);
        CollectionAssert.AreEqual(new[] { "explorer.exe" }, config.mouseHotkey.ProcessNames);
        Assert.AreNotEqual(config.mouseHotkey.UUID, config.quickMenuHotKey.UUID);

        config.quickMenuHotKey.Type = HotKeyType.Keyboard;
        config.quickMenuHotKey.SelectKey = EKey.Q;
        config.quickMenuHotKey.IsEnabled = true;
        config.quickMenuLayout.Applications["C:\\Apps\\CODE.EXE"] = [new("Plugin.A", "shared"), new("Plugin.B", "shared")];
        var json = JsonSerializer.Serialize(config, ConfigManger.DefaultOptions);
        var restored = JsonSerializer.Deserialize<KitopiaConfig>(json, ConfigManger.DefaultOptions)!;
        CollectionAssert.AreEqual(new[] { "Plugin.A", "Plugin.B" },
            restored.quickMenuLayout.GetApplicationActions("code").Select(action => action.Source).ToArray());
        Assert.IsTrue(restored.quickMenuLayout.GetConfiguredProcesses()
            .Contains("code", StringComparer.OrdinalIgnoreCase));
        Assert.IsEmpty(restored.quickMenuLayout.GetApplicationActions("code-insiders"));
        Assert.AreEqual(HotKeyType.Keyboard, restored.quickMenuHotKey.Type);
        Assert.AreEqual(EKey.Q, restored.quickMenuHotKey.SelectKey);
        Assert.IsTrue(restored.quickMenuHotKey.IsEnabled);
        Assert.AreEqual(EKey.空格, restored.mouseHotkey.SelectKey);
    }

    [TestMethod]
    public void FeatureAndHotKey_OpenMenu_ViaSeparateCallbackFromFilePreview()
    {
        var sink = new EntryPoints();
        using var services = new ServiceCollection()
            .AddSingleton<IQuickMenuService>(sink)
            .AddSingleton<IMouseQuickWindowService>(sink)
            .BuildServiceProvider();
        var oldServices = ServiceManager.Services;
        try
        {
            ServiceManager.Services = services;
            var config = new KitopiaConfig();
            config.BeforeLoad();
            ((Action<HotKeyModel>)config.invokes["quickMenuHotKeyAction"])(config.quickMenuHotKey);
            ((Action<HotKeyModel>)config.invokes["mouseHotkeyAction"])(config.mouseHotkey);
            config.EditQuickMenu();
            Assert.IsFalse(PluginOverall.AllFeatures.Any(feature => feature.Id == "action-palette"));
            ((IQuickMenuService)services.GetRequiredService<IQuickMenuService>()).Toggle();
            CollectionAssert.AreEqual(new HotKeyModel?[] { config.quickMenuHotKey, null }, sink.MenuTriggers);
            Assert.AreEqual(1, sink.PreviewCount);
            Assert.AreEqual(1, sink.EditCount);
        }
        finally
        {
            ServiceManager.Services = oldServices;
        }
    }

    [TestMethod]
    public void Config_LegacyGlobalLayoutIsIgnoredWhileAppMappingsLoad()
    {
        const string json = """{"Global":[{"Source":"Kitopia","Id":"settings"}],"Applications":{"explorer":[{"Source":"Kitopia","Id":"mouse-quick"},{"Source":"Kitopia","Id":"file-locksmith"},{"Source":"Kitopia","Id":"lan-file-share"}],"code":[{"Source":"Plugin.Legacy","Id":"compile"}]}}""";
        var layout = JsonSerializer.Deserialize<QuickMenuLayout>(json, ConfigManger.DefaultOptions)!;
        Assert.HasCount(3, layout.GetApplicationActions("explorer"));
        Assert.AreEqual("compile", layout.GetApplicationActions("code").Single().Id);
    }

    [TestMethod]
    public void ActionResolution_UsesBothSourceAndId_AndAvoidsOpeningItself()
    {
        FeatureInfo[] features =
        [
            new() { Source = "Plugin.A", Id = "shared", Name = "A", Category = "", Description = "", IconSymbol = 1, Order = 0, ExecuteAsync = _ => Task.CompletedTask },
            new() { Source = "Plugin.B", Id = "shared", Name = "B", Category = "", Description = "", IconSymbol = 1, Order = 0, ExecuteAsync = _ => Task.CompletedTask }
        ];
        var action = new QuickMenuAction("Plugin.B", "shared");
        Assert.AreSame(features[1], action.Resolve(features));
        Assert.IsNull(action.Resolve(features.Take(1)));
        Assert.IsNull(new QuickMenuAction("Kitopia", "action-palette").Resolve(PluginOverall.AllFeatures));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Panel_WheelPagesOnlyHoveredSection_AndLeftClickRunsAfterClosing(bool dark)
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(QuickMenuTests));
        await session.Dispatch(() =>
        {
            var config = new KitopiaConfig();
            var layout = config.quickMenuLayout;
            layout.Applications["explorer"] = [.. layout.Applications["explorer"],
                new("Plugin.Missing", "unavailable-example"), new("Kitopia", "settings"),
                new("Kitopia", "hotkey"), new("Kitopia", "scenario")];
            var chosen = new List<QuickMenuAction>();
            var closed = false;
            using var screenshotLanguage = new LanguageScope(dark ? "en-US" : "zh-CN");
            var window = new QuickMenuWindow(layout, "Explorer", hasSelectedFiles: true, (action, _) =>
            {
                Assert.IsTrue(closed, "Close the palette before running an action.");
                chosen.Add(action);
                return Task.CompletedTask;
            }, _ => Assert.Fail("An action click should not open the layout editor."))
            {
                RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light
            };
            window.Closed += (_, _) => closed = true;
            window.ShowAt(new PixelPoint(250, 250));
            try
            {
                Dispatcher.UIThread.RunJobs();
                var tiles = window.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("action")).ToArray();
                Assert.HasCount(4, tiles);
                Assert.IsFalse(tiles.Single(button => ((QuickMenuTile)button.DataContext!).Action.Source == "Plugin.Missing").IsEnabled);
                var surface = (Border)window.Content!;
                Assert.AreEqual(new CornerRadius(12), surface.CornerRadius);
                Assert.AreEqual(dark ? Color.Parse("#2C2C2C") : Colors.White, ((ISolidColorBrush)surface.Background!).Color);
                Assert.IsTrue(tiles.All(button => button.CornerRadius == new CornerRadius(6)));
                SaveFrame(window, dark ? "quick-menu-dark.png" : "quick-menu-light.png");

                var firstPoint = tiles[0].TranslatePoint(new Point(12, 12), window)!.Value;
                window.MouseMove(firstPoint);
                window.MouseDown(firstPoint, MouseButton.Middle);
                window.MouseUp(firstPoint, MouseButton.Middle);
                Assert.IsEmpty(chosen);
                Assert.IsTrue(window.IsVisible);

                window.MouseWheel(firstPoint, new Vector(0, -1));
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("settings", window.ApplicationSection.Tiles[0].Action.Id);
                Assert.AreEqual("hotkey", window.ApplicationSection.Tiles[1].Action.Id);
                var target = window.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.DataContext is QuickMenuTile { Action.Id: "settings" });
                Click(window, target);
                CollectionAssert.AreEqual(new[] { new QuickMenuAction("Kitopia", "settings") }, chosen);
                Assert.IsFalse(window.IsVisible);
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
            return true;
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task Panel_EscapeAndEmptyContext_NeverRunAnAction()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(QuickMenuTests));
        await session.Dispatch(() =>
        {
            string? edited = null;
            QuickMenuWindow Open() => new(new QuickMenuLayout(), "notepad", hasSelectedFiles: false,
                (_, _) =>
                {
                    Assert.Fail("Dismissal and edit must not select an action.");
                    return Task.CompletedTask;
                }, name => edited = name);
            var window = Open();
            window.ShowAt(new PixelPoint(250, 250));
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(window.ApplicationSection!.IsEmpty);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.IsFalse(window.IsVisible);
            Assert.IsNull(edited);

            window = Open();
            window.ShowAt(new PixelPoint(250, 250));
            Dispatcher.UIThread.RunJobs();
            var addButton = window.GetVisualDescendants().OfType<Button>().Single(button => button.IsEffectivelyVisible &&
                button.DataContext is QuickMenuSectionViewModel { ProcessName: "notepad" } && button.Content is string);
            Click(window, addButton);
            Assert.IsFalse(window.IsVisible);
            Assert.AreEqual("notepad", edited);
            return true;
        }, CancellationToken.None);
    }

    [TestMethod]
    public void Editor_CanonicalizesExeMappingsBeforeEditingAndRemoving()
    {
        var layout = new QuickMenuLayout
        {
            Applications = new(StringComparer.OrdinalIgnoreCase)
            {
                [@"C:\Apps\CODE.EXE"] = [new("Plugin.Legacy", "compile")]
            }
        };
        var editor = new QuickMenuEditorViewModel(layout, new KitopiaConfig().quickMenuHotKey, "code.exe");

        Assert.IsNotNull(editor.SelectedScope);
        Assert.IsTrue(string.Equals("code", HotKeyModel.NormalizeProcessName(editor.SelectedScope!.ProcessName),
            StringComparison.OrdinalIgnoreCase));
        Assert.HasCount(1, editor.Scopes);
        Assert.AreEqual("compile", editor.OrderedActions.Single().Action.Id);

        editor.SelectedIndex = 0;
        editor.SelectedAvailableAction = editor.AvailableActions.Single(tile => tile.Action.Id == "search");
        editor.ReplaceActionCommand.Execute(null);
        Assert.AreEqual("search", editor.Draft.GetApplicationActions("code").Single().Id);
        Assert.IsTrue(string.Equals("code", HotKeyModel.NormalizeProcessName(editor.Draft.Applications.Keys.Single()),
            StringComparison.OrdinalIgnoreCase));

        editor.RemoveActionCommand.Execute(null);
        Assert.IsEmpty(editor.Draft.GetApplicationActions("code"));
        Assert.IsEmpty(editor.Draft.Applications);
        Assert.AreEqual("compile", layout.Applications[@"C:\Apps\CODE.EXE"].Single().Id);
    }

    [TestMethod]
    public async Task Editor_AddsReplacesReordersAndRemovesActions_AndSavesOnlyOnConfirmation()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(QuickMenuTests));
        await session.Dispatch(() =>
        {
            var config = new KitopiaConfig();
            var original = config.quickMenuLayout;
            var editor = new QuickMenuEditorViewModel(original, config.quickMenuHotKey, "EXPLORER.EXE");
            Assert.AreEqual("explorer", editor.SelectedScope!.ProcessName);
            editor.ApplicationName = @"C:\Apps\Code.EXE";
            editor.AddApplicationCommand.Execute(null);
            Assert.AreEqual("code", editor.SelectedScope!.ProcessName);
            Assert.IsEmpty(editor.OrderedActions);
            Assert.IsFalse(editor.RemoveActionCommand.CanExecute(null));
            editor.SelectedAvailableAction = editor.AvailableActions.Single(tile => tile.Action.Id == "search");
            editor.AddActionCommand.Execute(null);
            editor.SelectedAvailableAction = editor.AvailableActions.Single(tile => tile.Action.Id == "ocr");
            editor.AddActionCommand.Execute(null);
            editor.MoveUpCommand.Execute(null);
            editor.SelectedAvailableAction = editor.AvailableActions.Single(tile => tile.Action.Id == "screen-capture");
            editor.ReplaceActionCommand.Execute(null);
            editor.SelectedIndex = 1;
            editor.RemoveActionCommand.Execute(null);
            editor.SelectedScope = editor.Scopes[0];
            Assert.HasCount(3, editor.OrderedActions);
            Assert.IsFalse(original.Applications.ContainsKey("code"));
            editor.SelectedScope = editor.Scopes.Single(scope => scope.ProcessName == "code");
            Assert.AreEqual("screen-capture", editor.OrderedActions.Single().Action.Id);

            QuickMenuLayout? saved = null;
            var window = new QuickMenuEditorWindow(editor, layout => { saved = layout; return Task.FromResult(true); });
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var picker = window.GetVisualDescendants().OfType<ComboBox>().First();
                Assert.AreEqual(editor.SelectedScope, picker.SelectedItem);
                Assert.IsNull(saved);
                SaveFrame(window, "quick-menu-editor.png");
                var save = window.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, Lang.Get("lang.kitopia.save")));
                Click(window, save);
                Assert.IsFalse(window.IsVisible);
                Assert.AreEqual("screen-capture", saved!.GetApplicationActions("CODE").Single().Id);
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
            return true;
        }, CancellationToken.None);
    }

    [TestMethod]
    public void QuickMenuScope_IsDerivedFromConfiguredApplicationsBeforeCheckingWindow()
    {
        var configs = ConfigManger.Configs;
        var oldServices = ServiceManager.Services;
        var config = new KitopiaConfig();
        config.quickMenuHotKey.ProcessScope = HotKeyProcessScope.All;
        config.quickMenuHotKey.ProcessNames = [];
        config.quickMenuLayout.Applications.Clear();
        using var services = new ServiceCollection().BuildServiceProvider();
        try
        {
            ConfigManger.Configs = new Dictionary<string, ConfigBase> { [config.Name] = config };
            ServiceManager.Services = services;
            Assert.IsFalse(HotKeyImpl.CanExecuteInWindow(config.quickMenuHotKey, HWND.NULL));
            Assert.AreEqual(HotKeyProcessScope.Include, config.quickMenuHotKey.ProcessScope);
            Assert.IsEmpty(config.quickMenuHotKey.ProcessNames);
        }
        finally
        {
            ConfigManger.Configs = configs;
            ServiceManager.Services = oldServices;
        }
    }

    [TestMethod]
    public void ShortcutScope_OnlyThisMenusWindowCanBypassItsProcessScopeForDismissal()
    {
        var configs = ConfigManger.Configs;
        var oldServices = ServiceManager.Services;
        var config = new KitopiaConfig();
        config.quickMenuHotKey.ProcessScope = HotKeyProcessScope.Include;
        config.quickMenuHotKey.ProcessNames = ["no-such-process.exe"];
        var sink = new EntryPoints { MenuHandle = 123 };
        using var services = new ServiceCollection().AddSingleton<IQuickMenuService>(sink).BuildServiceProvider();
        try
        {
            ConfigManger.Configs = new Dictionary<string, ConfigBase> { [config.Name] = config };
            ServiceManager.Services = services;
            Assert.IsTrue(HotKeyImpl.CanExecuteInWindow(config.quickMenuHotKey, (HWND)sink.MenuHandle));
            Assert.IsFalse(HotKeyImpl.CanExecuteInWindow(config.quickMenuHotKey, HWND.NULL));
            Assert.IsFalse(HotKeyImpl.CanExecuteInWindow(config.mouseHotkey, (HWND)sink.MenuHandle));
        }
        finally
        {
            ConfigManger.Configs = configs;
            ServiceManager.Services = oldServices;
        }
    }

    [TestMethod]
    public async Task ContextAction_OriginalWindowGone_NeverQueriesOtherExplorerWindows()
    {
        var sink = new EntryPoints();
        using var hook = new SimpleGlobalHook();
        var service = new QuickMenuService(new ConfigManger(), new WindowToolServiceWindow(), sink, sink, hook, null!);
        await service.RunAsync(QuickMenuAction.FilePreview, HWND.NULL, [], wasActive: true);
        Assert.AreEqual(0, sink.PreviewCount);
        Assert.AreEqual(Lang.Get("lang.kitopia.quick_menu.source_unavailable"), sink.Toasts.Single());
    }

    [TestMethod]
    public async Task ExplorerMenu_PassesCapturedPathsDirectlyToFileFeatures()
    {
        var sink = new EntryPoints();
        var oldServices = ServiceManager.Services;
        using var hook = new SimpleGlobalHook();
        using var services = new ServiceCollection()
            .AddSingleton<ILanFileShareWindow>(sink)
            .AddSingleton<IFileLocksmithWindow>(sink)
            .AddSingleton<IFeatureFilePicker>(sink)
            .BuildServiceProvider();
        ServiceManager.Services = services;
        try
        {
            var service = new QuickMenuService(new ConfigManger(), new WindowToolServiceWindow(), sink, sink, hook, null!);
            var paths = new[] { @"C:\Work\one.txt", @"C:\Work\two.txt" };
            await service.DispatchActionAsync(QuickMenuAction.LanFileShare, HWND.NULL, paths);
            CollectionAssert.AreEqual(paths, sink.SharedPaths);
            Assert.IsEmpty(sink.PickerRequests);

            await service.DispatchActionAsync(QuickMenuAction.FileLocksmith, HWND.NULL, paths);
            CollectionAssert.AreEqual(paths, sink.LockedPaths);
            Assert.IsEmpty(sink.PickerRequests);

            await service.DispatchActionAsync(QuickMenuAction.FilePreview, HWND.NULL, paths);
            CollectionAssert.AreEqual(paths, sink.PreviewPaths);
            Assert.IsEmpty(sink.PickerRequests);

            await service.DispatchActionAsync(QuickMenuAction.LanFileShare, HWND.NULL, []);
            Assert.AreEqual(Lang.Get("lang.kitopia.quick_menu.select_files"), sink.Toasts.Single());
        }
        finally
        {
            ServiceManager.Services = oldServices;
        }
    }

    [TestMethod]
    public async Task Panel_OutsidePress_ClosesEvenWithoutDeactivation()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(QuickMenuTests));
        await session.Dispatch(() =>
        {
            var window = new QuickMenuWindow(new QuickMenuLayout(), "explorer", hasSelectedFiles: false,
                (_, _) => Task.CompletedTask, _ => { });
            window.ShowAt(new PixelPoint(250, 250));
            try
            {
                Dispatcher.UIThread.RunJobs();
                window.DismissOnOutsidePress(window.PointToScreen(new Point(24, 24)));
                Assert.IsTrue(window.IsVisible);
                window.DismissOnOutsidePress(window.PointToScreen(new Point(-20, -20)));
                Assert.IsFalse(window.IsVisible);
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
            return true;
        }, CancellationToken.None);
    }

    private void SaveFrame(Window window, string name)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var frame = window.CaptureRenderedFrame();
        Assert.IsNotNull(frame);
        var path = Path.Combine(TestContext.TestRunDirectory!, name);
        frame.Save(path, PngBitmapEncoderOptions.Default);
        TestContext.AddResultFile(path);
    }

    private static void Click(Window window, Button button)
    {
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class LanguageScope : IDisposable
    {
        private readonly string _original = Lang.Current.Language;
        public LanguageScope(string language) => Lang.Current.UseLanguage(language);
        public void Dispose() => Lang.Current.UseLanguage(_original);
    }

    private sealed class EntryPoints : IQuickMenuService, IMouseQuickWindowService, IToastService,
        ILanFileShareWindow, IFileLocksmithWindow, IFeatureFilePicker
    {
        public List<HotKeyModel?> MenuTriggers { get; } = [];
        public List<string> Toasts { get; } = [];
        public List<string> SharedPaths { get; } = [];
        public List<string> LockedPaths { get; } = [];
        public List<string> PreviewPaths { get; } = [];
        public List<string> PickerRequests { get; } = [];
        public nint MenuHandle { get; init; }
        public int PreviewCount { get; private set; }
        public int EditCount { get; private set; }
        public void Toggle(HotKeyModel? trigger = null) => MenuTriggers.Add(trigger);
        public void EditLayout() => EditCount++;
        public bool OwnsWindow(nint handle) => handle != 0 && handle == MenuHandle;
        public void Open(nint? sourceWindow = null, IReadOnlyList<string>? selectedFiles = null)
        {
            PreviewCount++;
            if (selectedFiles is not null) PreviewPaths.AddRange(selectedFiles);
        }
        public void Show(IReadOnlyCollection<string> filePaths) => SharedPaths.AddRange(filePaths);
        public void Show(List<FileLockInfo> processes) { }
        public void ShowForScope(string? rootDir = null, IReadOnlyCollection<string>? targetPaths = null)
        {
            if (targetPaths is not null) LockedPaths.AddRange(targetPaths);
        }
        public Task<IReadOnlyList<string>> PickFilesAsync(string title, bool allowMultiple,
            CancellationToken cancellationToken = default)
        {
            PickerRequests.Add(title);
            throw new AssertFailedException("The contextual menu must not open a file picker.");
        }
        public Task<IReadOnlyList<string>> PickFoldersAsync(string title, bool allowMultiple,
            CancellationToken cancellationToken = default)
        {
            PickerRequests.Add(title);
            throw new AssertFailedException("The contextual menu must not open a folder picker.");
        }
        public void Init() { }
        public Task Show(string header, string text, NotificationType notificationType = NotificationType.Information,
            Window? dialogWindow = null)
        {
            Toasts.Add(text);
            return Task.CompletedTask;
        }
        public Task Show(ToastRequest request, Window? dialogWindow = null) => throw new NotSupportedException();
        public IToastProgressHandle ShowProgress(string header, string text, NotificationType notificationType,
            double initialProgress = 0, bool isIndeterminate = false) => throw new NotSupportedException();
        public bool HasUnreadSuppressedNotifications() => false;
        public bool TryOpenLatestSuppressedNotification() => false;
        public bool ShowSuppressedNotificationCenter() => false;
        public void ClearUnreadSuppressedNotifications() { }
        public void Unregister() { }
    }
}
