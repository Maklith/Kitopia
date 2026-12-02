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
using Kitopia.Desktop.Features.PluginHost;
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
        config.quickMenuLayout.Applications["C:\\Apps\\CODE.EXE"] = [new("plugin.a/shared"), new("plugin.b/shared")];
        var json = JsonSerializer.Serialize(config, ConfigManger.DefaultOptions);
        var restored = JsonSerializer.Deserialize<KitopiaConfig>(json, ConfigManger.DefaultOptions)!;
        CollectionAssert.AreEqual(new[] { "plugin.a/shared", "plugin.b/shared" },
            restored.quickMenuLayout.GetApplicationActions("code").Select(action => action.ActionId).ToArray());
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
            .AddDesktopPluginHost()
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
            Assert.IsNotNull(services.GetRequiredService<IActionRegistry>().Find("kitopia/search"));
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
        CollectionAssert.AreEqual(new[] { "kitopia/mouse-quick", "kitopia/file-locksmith", "kitopia/lan-file-share" },
            layout.GetApplicationActions("explorer").Select(action => action.ActionId).ToArray());
        Assert.AreEqual("plugin.legacy/compile", layout.GetApplicationActions("code").Single().ActionId);
        var migrated = JsonSerializer.Serialize(layout, ConfigManger.DefaultOptions);
        Assert.IsFalse(migrated.Contains("\"Source\"", StringComparison.Ordinal));
        Assert.IsFalse(migrated.Contains("\"Id\"", StringComparison.Ordinal));
        var restored = JsonSerializer.Deserialize<QuickMenuLayout>(migrated, ConfigManger.DefaultOptions)!;
        Assert.AreEqual("plugin.legacy/compile", restored.GetApplicationActions("code").Single().ActionId);
    }

    [TestMethod]
    public void Config_LegacyScreenshotAction_ResolvesToRegisteredAction()
    {
        const string json = """{"Applications":{"explorer":[{"Source":"Kitopia","Id":"screen-capture"}]}}""";
        var layout = JsonSerializer.Deserialize<QuickMenuLayout>(json, ConfigManger.DefaultOptions)!;
        var action = layout.GetApplicationActions("explorer").Single();
        Assert.AreEqual("kitopia/screenshot", action.ActionId);
        using var services = new ServiceCollection().AddDesktopPluginHost().BuildServiceProvider();
        var resolved = services.GetRequiredService<IActionRegistry>().Find(action.ActionId);
        Assert.IsNotNull(resolved);
        Assert.IsTrue(resolved.Definition.Surfaces.HasFlag(ActionSurface.QuickMenu));
        var migrated = JsonSerializer.Serialize(layout, ConfigManger.DefaultOptions);
        Assert.IsFalse(migrated.Contains("\"Source\"", StringComparison.Ordinal));
        Assert.IsFalse(migrated.Contains("\"Id\"", StringComparison.Ordinal));
        var restored = JsonSerializer.Deserialize<QuickMenuLayout>(migrated, ConfigManger.DefaultOptions)!;
        Assert.AreEqual(action, restored.GetApplicationActions("explorer").Single());
    }

    [TestMethod]
    public void QuickMenuAction_UsesStableActionIdWithoutSourceCollisions()
    {
        var action = new QuickMenuAction("plugin.b/shared");
        Assert.AreEqual("plugin.b/shared", action.ActionId);
        Assert.AreNotEqual(action, new QuickMenuAction("plugin.a/shared"));
        Assert.AreEqual("kitopia/mouse-quick", QuickMenuAction.FilePreview.ActionId);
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
                new("plugin.missing/unavailable-example"), new("kitopia/settings"),
                new("kitopia/hotkey"), new("kitopia/scenario")];
            var chosen = new List<QuickMenuAction>();
            var closed = false;
            using var screenshotLanguage = new LanguageScope(dark ? "en-US" : "zh-CN");
            var registry = CreateRegistry();
            var window = new QuickMenuWindow(layout, "Explorer", hasSelectedFiles: true, registry, (action, _) =>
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
                Assert.IsFalse(tiles.Single(button => ((QuickMenuTile)button.DataContext!).Action.ActionId == "plugin.missing/unavailable-example").IsEnabled);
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
                Assert.AreEqual("kitopia/settings", window.ApplicationSection.Tiles[0].Action.ActionId);
                Assert.AreEqual("kitopia/hotkey", window.ApplicationSection.Tiles[1].Action.ActionId);
                var target = window.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.DataContext is QuickMenuTile { Action.ActionId: "kitopia/settings" });
                Click(window, target);
                CollectionAssert.AreEqual(new[] { new QuickMenuAction("kitopia/settings") }, chosen);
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
                CreateRegistry(), (_, _) => Task.CompletedTask, name => edited = name);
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
                [@"C:\Apps\CODE.EXE"] = [new("plugin.legacy/compile")]
            }
        };
        var editor = new QuickMenuEditorViewModel(layout, new KitopiaConfig().quickMenuHotKey, "code.exe", CreateRegistry());

        Assert.IsNotNull(editor.SelectedScope);
        Assert.IsTrue(string.Equals("code", HotKeyModel.NormalizeProcessName(editor.SelectedScope!.ProcessName),
            StringComparison.OrdinalIgnoreCase));
        Assert.HasCount(1, editor.Scopes);
        Assert.AreEqual("plugin.legacy/compile", editor.OrderedActions.Single().Action.ActionId);

        editor.SelectedAvailableAction = editor.AvailableActions.Single(tile => tile.Action.ActionId == "kitopia/search");
        editor.SelectedIndex = 0;
        Assert.IsTrue(editor.ReplaceActionCommand.CanExecute(null));
        editor.ReplaceActionCommand.Execute(null);
        Assert.AreEqual("kitopia/search", editor.Draft.GetApplicationActions("code").Single().ActionId);
        Assert.IsTrue(string.Equals("code", HotKeyModel.NormalizeProcessName(editor.Draft.Applications.Keys.Single()),
            StringComparison.OrdinalIgnoreCase));

        editor.RemoveActionCommand.Execute(null);
        Assert.IsEmpty(editor.Draft.GetApplicationActions("code"));
        Assert.IsEmpty(editor.Draft.Applications);
        Assert.AreEqual("plugin.legacy/compile", layout.Applications[@"C:\Apps\CODE.EXE"].Single().ActionId);
    }

    [TestMethod]
    public async Task Editor_AddsReplacesReordersAndRemovesActions_AndSavesOnlyOnConfirmation()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(QuickMenuTests));
        await session.Dispatch(() =>
        {
            var config = new KitopiaConfig();
            var original = config.quickMenuLayout;
            var editor = new QuickMenuEditorViewModel(original, config.quickMenuHotKey, "EXPLORER.EXE", CreateRegistry());
            Assert.AreEqual("explorer", editor.SelectedScope!.ProcessName);
            editor.ApplicationName = @"C:\Apps\Code.EXE";
            editor.AddApplicationCommand.Execute(null);
            Assert.AreEqual("code", editor.SelectedScope!.ProcessName);
            Assert.IsEmpty(editor.OrderedActions);
            Assert.IsFalse(editor.RemoveActionCommand.CanExecute(null));
            editor.SelectedAvailableAction = editor.AvailableActions.Single(tile => tile.Action.ActionId == "kitopia/search");
            editor.AddActionCommand.Execute(null);
            editor.SelectedAvailableAction = editor.AvailableActions.Single(tile => tile.Action.ActionId == "kitopia/ocr");
            editor.AddActionCommand.Execute(null);
            editor.MoveUpCommand.Execute(null);
            editor.SelectedAvailableAction = editor.AvailableActions.Single(tile => tile.Action.ActionId == "kitopia/screenshot");
            editor.ReplaceActionCommand.Execute(null);
            editor.SelectedIndex = 1;
            editor.RemoveActionCommand.Execute(null);
            editor.SelectedScope = editor.Scopes[0];
            Assert.HasCount(3, editor.OrderedActions);
            Assert.IsFalse(original.Applications.ContainsKey("code"));
            editor.SelectedScope = editor.Scopes.Single(scope => scope.ProcessName == "code");
            Assert.AreEqual("kitopia/screenshot", editor.OrderedActions.Single().Action.ActionId);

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
                Assert.AreEqual("kitopia/screenshot", saved!.GetApplicationActions("CODE").Single().ActionId);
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
        var service = new QuickMenuService(new ConfigManger(), new WindowToolServiceWindow(), sink, hook, null!, CreateRegistry());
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
            .AddSingleton<IMouseQuickWindowService>(sink)
            .AddSingleton<IFeatureFilePicker>(sink)
            .AddSingleton<IToastService>(sink)
            .BuildServiceProvider();
        ServiceManager.Services = services;
        try
        {
            var registry = CreateRegistry(services);
            var service = new QuickMenuService(new ConfigManger(), new WindowToolServiceWindow(), sink, hook, null!, registry);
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
                CreateRegistry(), (_, _) => Task.CompletedTask, _ => { });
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

    private static ActionRegistry CreateRegistry(IServiceProvider? services = null)
    {
        services ??= new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        registry.Register(new TestAction("kitopia/settings", "Settings"));
        registry.Register(new TestAction("kitopia/hotkey", "Hotkeys"));
        registry.Register(new TestAction("kitopia/scenario", "Scenarios"));
        registry.Register(new TestAction("kitopia/search", "Search"));
        registry.Register(new TestAction("kitopia/ocr", "OCR"));
        registry.Register(new TestAction("kitopia/screenshot", "Screenshot"));
        registry.Register(new TestAction("kitopia/mouse-quick", "File preview",
            [new("files", ActionInputType.Files, Multiple: true)], context =>
            {
                services.GetRequiredService<IMouseQuickWindowService>().Open(
                    context.GetValue<nint>("sourceWindow"), context.GetValue<IReadOnlyList<string>>("files"));
                return Task.CompletedTask;
            }));
        registry.Register(new TestAction("kitopia/file-locksmith", "File locksmith",
            [new("files", ActionInputType.Files, Multiple: true)], context =>
            {
                services.GetRequiredService<IFileLocksmithWindow>().ShowForScope(
                    targetPaths: context.GetValue<IReadOnlyList<string>>("files"));
                return Task.CompletedTask;
            }));
        registry.Register(new TestAction("kitopia/lan-file-share", "LAN share",
            [new("files", ActionInputType.Files, Multiple: true)], context =>
            {
                var files = context.GetValue<IReadOnlyList<string>>("files") ?? [];
                if (files.Count == 0)
                {
                    services.GetRequiredService<IToastService>().Show("Quick menu", Lang.Get("lang.kitopia.quick_menu.select_files"));
                    return Task.CompletedTask;
                }
                services.GetRequiredService<ILanFileShareWindow>().Show(files);
                return Task.CompletedTask;
            }));
        return registry;
    }

    private sealed class TestAction(string id, string name,
        IReadOnlyList<ActionInputDefinition>? inputs = null, Func<ActionContext, Task>? execute = null) : IAction
    {
        public ActionDefinition Definition { get; } = new()
        {
            Id = id, Name = name, Description = name, Category = "Test", IconSymbol = 0xf00c, Order = 0,
            Surfaces = ActionSurface.QuickMenu, Inputs = inputs ?? []
        };

        public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask(execute?.Invoke(context) ?? Task.CompletedTask);
        }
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
