using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.Services.Account;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Features.ViewModel.Account;
using Kitopia.Desktop.Features.ViewModel.Pages;
using Kitopia.Desktop.Mcp;
using Kitopia.Desktop.Pages;
using Kitopia.Desktop.Services;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;
using PluginCore.CustomScenario.Attribute.ConfigField;
using PluginCore.Notifications;
using SettingsExpander = Kitopia.Desktop.Controls.SettingsExpander.SettingsExpander;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class SettingPageVisibilityTests
{
    [TestMethod]
    public Task AllSettings_VirtualizesCategoriesAndRevealsFilteredAndRequestedRows() => HeadlessTest.RunAsync(() =>
    {
        var originalServices = ServiceManager.Services;
        var originalConfigs = ConfigManger.Configs;
        using var provider = new ServiceCollection().AddSingleton<IAccountService, AccountService>()
            .AddSingleton<AccountCardViewModel>().BuildServiceProvider();
        var window = new Window { Width = 900, Height = 580 };
        try
        {
            ServiceManager.Services = provider;
            var config = new KitopiaConfig { Name = "KitopiaConfig" };
            ConfigManger.Configs = new() { [config.Name] = config };
            var page = new SettingPage();
            page.LoadAllConfigs();
            window.Content = page;
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var categories = page.FindControl<ItemsControl>("Categories")!;
            var scroll = page.FindControl<ScrollViewer>("SettingsScrollViewer")!;
            var search = page.FindControl<TextBox>("SearchBox")!;
            var tabs = page.FindControl<StackPanel>("CategoryTabsPanel")!.Children.OfType<Button>().ToArray();
            Assert.IsInstanceOfType<VirtualizingStackPanel>(categories.ItemsPanelRoot);
            Assert.IsLessThan(categories.ItemCount, categories.GetRealizedContainers().Count());
            Assert.IsEmpty(page.GetVisualDescendants().OfType<McpSettingsView>());
            var firstRow = page.GetVisualDescendants().OfType<SettingsExpander>().First();
            AssertVisible(firstRow);
            Assert.IsFalse(firstRow.GetVisualDescendants().OfType<Expander>().Any());
            AssertVisible((Control)firstRow.Footer!);
            scroll.ScrollToEnd();
            Dispatcher.UIThread.RunJobs();
            AssertVisible(page.GetVisualDescendants().OfType<McpSettingsView>().Single());
            tabs[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            AssertVisible(page.GetVisualDescendants().OfType<SettingsExpander>().First());
            search.Text = Lang.Get("lang.kitopia.mcp.title");
            Dispatcher.UIThread.RunJobs();
            AssertVisible(page.GetVisualDescendants().OfType<McpSettingsView>().Single());
            search.Text = string.Empty;
            Dispatcher.UIThread.RunJobs();
            AssertVisible(page.GetVisualDescendants().OfType<SettingsExpander>().First());
            page.LoadAllConfigs(nameof(KitopiaConfig.processUsageRefreshMilliseconds));
            Dispatcher.UIThread.RunJobs();
            AssertVisible(page.GetVisualDescendants().OfType<SettingsExpander>().Single(row =>
                Equals(row.Header, Lang.Get("lang.kitopia.process_usage_refresh_interval"))));
            page.LoadAllConfigs(nameof(KitopiaConfig.mcpEnabled));
            Dispatcher.UIThread.RunJobs();
            AssertVisible(page.GetVisualDescendants().OfType<McpSettingsView>().Single());
            window.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.IsEmpty(categories.Items);

            void AssertVisible(Control target)
            {
                Assert.IsTrue(target.IsEffectivelyVisible);
                var top = target.TranslatePoint(default, scroll)!.Value.Y;
                Assert.IsTrue(top < scroll.Viewport.Height && top + target.Bounds.Height > 0,
                    $"{target} outside viewport: {top}, {target.Bounds.Height}, {scroll.Viewport.Height}");
            }
        }
        finally
        {
            try { window.Close(); }
            finally
            {
                ConfigManger.Configs = originalConfigs;
                ServiceManager.Services = originalServices;
            }
        }
    });

    [TestMethod]
    public async Task WithoutPlatformServices_HidesUnavailableSettingsAndDisablesHotKeyCommands()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var originalServices = ServiceManager.Services;
            var originalConfigs = ConfigManger.Configs;
            using var provider = new ServiceCollection().AddSingleton<IAccountService, AccountService>()
                .AddSingleton<AccountCardViewModel>().BuildServiceProvider();
            try
            {
                ServiceManager.Services = provider;
                var config = new KitopiaConfig();
                config.BeforeLoad();
                ConfigManger.Configs = new() { [config.Name] = config };
                var page = new SettingPage();
                page.LoadAllConfigs(nameof(KitopiaConfig.checkKitopiaCompanion));
                var rows = page.GetLogicalDescendants().OfType<SettingsExpander>().ToArray();
                Assert.IsTrue(rows.Any(row => Equals(row.Header, Lang.Get("lang.kitopia.theme"))));
                foreach (var key in new[] { "start_automatically", "prefer_early_startup", "check_for_updates",
                             "capture_method", "capture_mouse_input", "check_companion_installation" })
                    Assert.IsFalse(rows.Any(row => Equals(row.Header, Lang.Get("lang.kitopia." + key))), key);
                Assert.IsFalse(rows.Any(row => row.Footer is HotKeyShow));
                Assert.IsEmpty(((Func<IEnumerable<string>>)config.invokes["截图方法列表"])().ToArray());
                var hotkeys = new HotKeyManagerPageViewModel();
                Assert.IsFalse(hotkeys.IsSupported);
                Assert.IsEmpty(hotkeys.KeyModels);
                var control = new HotKeyShow { HotKeyModel = config.searchHotKey };
                Assert.IsFalse(control.IsActivated);
                foreach (var command in new[] { control.EditHotKey, control.RemoveHotKey, control.ToggleHotKey, control.RetryHotKey })
                {
                    Assert.IsFalse(command.CanExecute(null));
                    command.Execute(null);
                }
                Assert.IsTrue(config.searchHotKey.IsEnabled);
                Assert.IsTrue(config.autoStart);
            }
            finally
            {
                ConfigManger.Configs = originalConfigs;
                ServiceManager.Services = originalServices;
            }
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Settings_ThemeChanges_UpdateExistingCardsAndTabsAndKeepAccountCompact(bool initiallyDark)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var originalServices = ServiceManager.Services;
            var originalConfigs = ConfigManger.Configs;
            using var provider = new ServiceCollection().AddSingleton<IAccountService, AccountService>()
                .AddSingleton<AccountCardViewModel>().BuildServiceProvider();
            ServiceManager.Services = provider;
            ConfigManger.Configs = new Dictionary<string, ConfigBase>
            {
                ["KitopiaConfig"] = new KitopiaConfig { Name = "KitopiaConfig" }
            };
            var page = new SettingPage();
            var window = new Window
            {
                Content = page, Width = 1100, Height = 760,
                RequestedThemeVariant = initiallyDark ? ThemeVariant.Dark : ThemeVariant.Light
            };
            try
            {
                page.LoadAllConfigs();
                window.Show();
                var tabs = page.FindControl<StackPanel>("CategoryTabsPanel")!.Children.OfType<Button>().ToArray();
                var categoryScroll = tabs[0].FindAncestorOfType<ScrollViewer>()!;
                var scrollBar = categoryScroll.GetVisualDescendants().OfType<ScrollBar>()
                    .Single(bar => bar.Orientation == Avalonia.Layout.Orientation.Horizontal);
                var card = page.GetLogicalDescendants().OfType<Border>().First(border =>
                    border.Child is StackPanel stack && stack.Children.Count == 2 &&
                    stack.Children[0] is Border { Child: Grid } && stack.Children[1] is StackPanel);
                var headerBand = (Border)((StackPanel)card.Child!).Children[0];
                var header = headerBand.GetLogicalDescendants().OfType<TextBlock>().First();
                var icon = headerBand.GetLogicalDescendants().OfType<FontIcon>().Single();
                var account = page.GetLogicalDescendants().OfType<AccountCardControl>().Single();
                var vm = provider.GetRequiredService<AccountCardViewModel>();

                foreach (var dark in new[] { initiallyDark, !initiallyDark, initiallyDark })
                {
                    window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
                    Dispatcher.UIThread.RunJobs();
                    foreach (var (key, actual) in new[]
                             {
                                 ("KitopiaCardBackgroundBrush", card.Background),
                                 ("KitopiaCardBorderBrush", card.BorderBrush),
                                 ("SemiColorText0", header.Foreground),
                                 ("KitopiaPrimaryBrush", icon.Foreground),
                                 ("KitopiaPrimaryLightBrush", headerBand.Background),
                                 ("KitopiaCardBorderBrush", headerBand.BorderBrush),
                                 ("KitopiaPrimaryLightBrush", tabs[0].Background),
                                 ("KitopiaPrimaryBrush", tabs[0].Foreground),
                                 ("SemiColorText0", tabs[1].Foreground)
                             })
                    {
                        var expected = (ISolidColorBrush)page.FindResource(window.ActualThemeVariant, key)!;
                        Assert.AreEqual(expected.Color, ((ISolidColorBrush)actual!).Color, key);
                        Assert.AreEqual(expected.Opacity, actual.Opacity, key);
                    }
                    Assert.AreEqual(0, card.BoxShadow.Count);
                    Assert.AreEqual(new Thickness(0, 0, 0, 1), headerBand.BorderThickness);
                    Assert.AreEqual(0.35, card.Background!.Opacity);
                    var rowBackgrounds = card.GetVisualDescendants().OfType<Border>()
                        .Where(border =>
                            border.Name == "Root" && border.TemplatedParent is Kitopia.Desktop.Controls.SettingsExpander.SettingsExpanderItem { Name: "ContentHost" } ||
                            border.Name == "Root" && border.TemplatedParent is Avalonia.Controls.Primitives.ToggleButton { Name: "ToggleButton" } ||
                            border.Name == "ExpanderContent" && border.TemplatedParent is Expander { Name: "Expander" }).ToArray();
                    Assert.IsNotEmpty(rowBackgrounds);
                    foreach (var rowBackground in rowBackgrounds)
                        Assert.AreEqual(0, ((ISolidColorBrush)rowBackground.Background!).Color.A);
                    tabs[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.AreEqual(((ISolidColorBrush)page.FindResource(window.ActualThemeVariant, "SemiColorFill0")!).Color,
                        ((ISolidColorBrush)tabs[0].Background!).Color);
                    Assert.AreEqual(((ISolidColorBrush)page.FindResource(window.ActualThemeVariant, "KitopiaPrimaryBrush")!).Color,
                        ((ISolidColorBrush)tabs[1].Foreground!).Color);
                    tabs[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                    foreach (var width in new[] { 1100, 640 })
                    foreach (var state in new[] { "signed-out", "authorizing", "signed-in" })
                    {
                        window.Width = width;
                        vm.IsLoggedIn = state == "signed-in";
                        vm.IsLoggingIn = state == "authorizing";
                        vm.DisplayName = "Kitopia User";
                        vm.UserName = "kitopia";
                        vm.Email = "user@example.com";
                        vm.PrimaryRole = "User";
                        Dispatcher.UIThread.RunJobs();
                        if (width == 640)
                        {
                            Assert.IsTrue(categoryScroll.ScrollBarMaximum.X > 0);
                            Assert.IsTrue(scrollBar.IsVisible);
                            window.MouseMove(scrollBar.TranslatePoint(new Point(30, scrollBar.Bounds.Height - 1), window)!.Value);
                            Dispatcher.UIThread.RunJobs();
                            var tabBottom = tabs[0].TranslatePoint(new Point(0, tabs[0].Bounds.Height), scrollBar)!.Value.Y;
                            Assert.IsTrue(tabBottom <= 0, $"Category scrollbar overlaps the tabs by {tabBottom} DIP.");
                        }
                        Assert.IsLessThanOrEqualTo(64.0, account.Bounds.Height,
                            $"Account strip must stay compact: {width}/{state}.");
                        var accountBorder = (Border)account.Content!;
                        Assert.AreEqual(((ISolidColorBrush)page.FindResource(window.ActualThemeVariant, "KitopiaCardBackgroundBrush")!).Color,
                            ((ISolidColorBrush)accountBorder.Background!).Color);
                        Assert.AreEqual(0.35, accountBorder.Background!.Opacity);
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    }
                }
            }
            finally
            {
                window.Close();
                ConfigManger.Configs = originalConfigs;
                ServiceManager.Services = originalServices;
            }
            return true;
        });
    }

    [TestMethod]
    [DataRow("zh-CN")]
    [DataRow("en-US")]
    public async Task CategoryTabs_VerticalMouseWheel_ScrollsHorizontally(string language)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var originalLanguage = Lang.Current.Language;
            var originalServices = ServiceManager.Services;
            var originalConfigs = ConfigManger.Configs;
            using var provider = new ServiceCollection().AddSingleton<IAccountService, AccountService>()
                .AddSingleton<AccountCardViewModel>().BuildServiceProvider();
            ServiceManager.Services = provider;
            ConfigManger.Configs = new Dictionary<string, ConfigBase>
            {
                ["KitopiaConfig"] = new KitopiaConfig { Name = "KitopiaConfig" }
            };
            var page = new SettingPage();
            var window = new Window { Content = page, Width = 640, Height = 760 };
            try
            {
                Lang.Current.UseLanguage(language);
                page.LoadAllConfigs();
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var tabs = page.FindControl<StackPanel>("CategoryTabsPanel")!.Children.OfType<Button>().ToArray();
                var categoryScroll = page.FindControl<ScrollViewer>("CategoryTabsScrollViewer")!;
                Assert.IsTrue(categoryScroll.ScrollBarMaximum.X > 0);
                Assert.AreEqual(0, categoryScroll.Offset.X);

                // Capture both viewport points before scrolling; narrow labels such as "All" shift past x=0 after one 48 DIP step.
                var tabPoint = tabs[0].TranslatePoint(new Point(tabs[0].Bounds.Width / 2, tabs[0].Bounds.Height / 2), window)!.Value;
                var gapPoint = tabs[0].TranslatePoint(new Point(tabs[0].Bounds.Width + 2, tabs[0].Bounds.Height / 2), window)!.Value;

                window.MouseWheel(gapPoint, new Vector(0, -1));
                Dispatcher.UIThread.RunJobs();
                Assert.IsGreaterThan(0, categoryScroll.Offset.X);

                window.MouseWheel(gapPoint, new Vector(0, 10));
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, categoryScroll.Offset.X);

                window.MouseWheel(tabPoint, new Vector(0, -1));
                Dispatcher.UIThread.RunJobs();
                Assert.IsGreaterThan(0, categoryScroll.Offset.X);

                window.MouseWheel(tabPoint, new Vector(0, 10));
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, categoryScroll.Offset.X);

                window.MouseWheel(tabPoint, new Vector(-1, 0));
                Dispatcher.UIThread.RunJobs();
                Assert.IsGreaterThan(0, categoryScroll.Offset.X);
            }
            finally
            {
                window.Close();
                Lang.Current.UseLanguage(originalLanguage);
                ConfigManger.Configs = originalConfigs;
                ServiceManager.Services = originalServices;
            }
            return true;
        });
    }

    [TestMethod]
    [DataRow("zh-CN", 760, false)]
    [DataRow("en-US", 360, true)]
    public async Task McpSettings_AgentActionsAndTokenConfirmation_ReflectSavedState(string language, int width, bool dark)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var originalLanguage = Lang.Current.Language;
            var originalServices = ServiceManager.Services;
            var home = Directory.CreateTempSubdirectory("kitopia-mcp-view-");
            var window = new Window
            {
                Width = width, Height = 840,
                RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light
            };
            using var services = new ServiceCollection().AddSingleton<IPromptService, DesktopPromptService>()
                .BuildServiceProvider();
            try
            {
                Lang.Current.UseLanguage(language);
                ServiceManager.Services = services;
                await using var server = new McpServerHost(services);
                var model = new McpSettingsViewModel(new KitopiaConfig(), server);
                await model.RefreshCommand.ExecutionTask!;
                var configured = new McpAgent("Claude Code", Path.Combine(home.FullName, "claude.json"));
                configured.Configure(model.Endpoint, new string('A', 64));
                configured.ReadStatus();
                var conflict = new McpAgent("Cursor", Path.Combine(home.FullName, "cursor.json"));
                File.WriteAllText(conflict.ConfigPath, "{broken");
                conflict.ReadStatus();
                model.Agents = [new McpAgent("Pi", Path.Combine(home.FullName, "pi.json")), configured, conflict];
                model.AgentFeedbackKey = string.Empty;
                var view = new McpSettingsView { DataContext = model, Margin = new Thickness(16) };
                window.Content = new Grid
                {
                    Children = { new ScrollViewer { Content = view }, new Ursa.Controls.OverlayDialogHost { IsAnimationDisabled = true } }
                };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var labels = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("action")).ToArray();
                CollectionAssert.AreEqual(new[] { Lang.Get("lang.kitopia.configure"), Lang.Get("lang.kitopia.mcp.agent_remove"),
                    Lang.Get("lang.kitopia.mcp.agent_issue") }, labels.Select(t => t.Text).ToArray());
                foreach (var label in labels)
                    Assert.IsTrue(label.TranslatePoint(new Point(label.Bounds.Width, 0), view)!.Value.X <= view.Bounds.Width);
                var port = view.GetLogicalDescendants().OfType<TextBox>().Single();
                Assert.IsFalse(model.HasPendingPort);
                port.Text = "37001";
                Assert.IsTrue(model.HasPendingPort);
                Assert.AreEqual("37001", model.Port);
                Assert.AreEqual("http://127.0.0.1:30513/mcp", view.GetLogicalDescendants().OfType<SelectableTextBlock>().Single(t => t.IsEffectivelyVisible).Text);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();

                port.Text = "30513";
                Assert.IsFalse(model.HasPendingPort);
                var rotate = view.FindControl<Button>("RotateToken")!;
                Assert.IsNull(rotate.Command);
                rotate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                var dialog = window.GetVisualDescendants().OfType<ModalPromptContent>().Single();
                var prompt = (ModalPromptViewModel)dialog.DataContext!;
                Assert.AreEqual(Lang.Get("lang.kitopia.mcp.rotate_warning"), prompt.Body);
                Assert.AreEqual(Lang.Get("lang.kitopia.mcp.regenerate"), prompt.Actions.Single(a => a.IsPrimary).Label);
                prompt.Actions.Single(a => a.Label == Lang.Get("lang.kitopia.cancel")).Command.Execute(null);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.IsFalse(window.GetVisualDescendants().OfType<ModalPromptContent>().Any());
                Assert.IsNull(model.RegenerateCommand.ExecutionTask);
                rotate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                dialog = window.GetVisualDescendants().OfType<ModalPromptContent>().Single();
                ((ModalPromptViewModel)dialog.DataContext!).Actions.Single(a => a.IsPrimary).Command.Execute(null);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                // The detached test config cannot rotate the real token.
                Assert.IsNotNull(model.RegenerateCommand.ExecutionTask);

                view.GetLogicalDescendants().OfType<Expander>().Single().IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                var choices = view.GetVisualDescendants().OfType<ComboBox>().ToArray();
                Assert.HasCount(model.Operations.Length, choices);
                choices[0].SelectedItem = McpPermission.Deny;
                Assert.AreEqual(McpPermission.Deny, model.Operations[0].Permission);
            }
            finally
            {
                try { window.Close(); }
                finally
                {
                    ServiceManager.Services = originalServices;
                    home.Delete(true);
                    Lang.Current.UseLanguage(originalLanguage);
                }
            }
            return true;
        });
    }

    [TestMethod]
    public async Task ImageSaveDirectory_PickOrCancel_ShowsCurrentPathAndPersistsSelection()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var originalServices = ServiceManager.Services;
            var originalConfigs = ConfigManger.Configs;
            var originalPluginConfig = KitopiaEx.Config.INSTANCE;
            var assembly = typeof(KitopiaEx.Config).Assembly;
            var needsRegistration = !Lang.Current.Keys.Contains("lang.kitopiaex.kitopiaex_settings");
            var picker = new FolderPicker();
            using var provider = new ServiceCollection().AddSingleton<IFeatureFilePicker>(picker).BuildServiceProvider();
            ServiceManager.Services = provider;
            var key = "test-image-save-directory-" + Guid.NewGuid().ToString("N");
            var config = new KitopiaEx.Config { Name = key, ImageSaveDirectory = " " };
            config.AfterLoad();
            ConfigManger.Configs = new Dictionary<string, ConfigBase> { [key] = config };
            var page = new SettingPage();
            var window = new Window { Content = page, Width = 900, Height = 850 };
            var configPath = KitopiaPaths.GetConfigFilePath(key);
            try
            {
                if (needsRegistration) Lang.Current.RegisterAssembly(assembly);
                page.ChangeConfig(config);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var row = page.GetLogicalDescendants().OfType<SettingsExpander>().Single(item => item.Footer is Grid);
                var control = (Grid)row.Footer!;
                var label = control.Children.OfType<TextBox>().Single();
                var button = control.Children.OfType<Button>().Single();
                var command = (IAsyncRelayCommand)button.Command!;
                Assert.AreEqual(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"), label.Text);
                Assert.AreEqual(0, Grid.GetColumn(label));
                Assert.AreEqual(1, Grid.GetColumn(button));
                Assert.IsTrue(label.IsReadOnly);
                var changes = 0;
                config.ConfigChanged += (_, args) =>
                {
                    if (args.Name == nameof(config.ImageSaveDirectory)) changes++;
                };

                await command.ExecuteAsync(null);
                Assert.AreEqual(0, changes);
                Assert.AreEqual(config.ImageSaveDirectory, label.Text);
                Assert.IsFalse(picker.AllowMultiple);

                picker.Paths = [Path.Combine(Path.GetTempPath(), "Kitopia images", new string('x', 100))];
                await command.ExecuteAsync(null);
                Assert.AreEqual(picker.Paths[0], config.ImageSaveDirectory);
                Assert.AreEqual(config.ImageSaveDirectory, label.Text);
                Assert.AreEqual(label.Text, ToolTip.GetTip(label));
                await command.ExecuteAsync(null);
                Assert.AreEqual(1, changes);

                foreach (var displayPath in new[]
                         {
                             Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                             picker.Paths[0]
                         })
                    foreach (var width in new[] { 900, 640 })
                    {
                        picker.Paths = [displayPath];
                        await command.ExecuteAsync(null);
                        window.Width = width;
                        Dispatcher.UIThread.RunJobs();
                        row.BringIntoView();
                        Dispatcher.UIThread.RunJobs();
                        Assert.IsGreaterThan(0, label.Bounds.Width);
                        Assert.IsLessThanOrEqualTo(button.Bounds.X, label.Bounds.Right);
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    }

                page.ChangeConfig(config);
                Assert.IsNull(button.Command);
                var restored = JsonSerializer.Deserialize<KitopiaEx.Config>(File.ReadAllText(configPath), ConfigManger.DefaultOptions)!;
                Assert.AreEqual(picker.Paths[0], restored.ImageSaveDirectory);
                var restoredControl = (Grid)page.GetLogicalDescendants().OfType<SettingsExpander>()
                    .Single(item => item.Footer is Grid).Footer!;
                Assert.AreEqual(restored.ImageSaveDirectory, restoredControl.Children.OfType<TextBox>().Single().Text);
            }
            finally
            {
                try { window.Close(); }
                finally
                {
                    ConfigManger.RemoveConfig(key);
                    ConfigManger.Configs = originalConfigs;
                    ServiceManager.Services = originalServices;
                    KitopiaEx.Config.INSTANCE = originalPluginConfig;
                    if (needsRegistration) Lang.Current.UnregisterAssembly(assembly.GetName().Name!);
                    File.Delete(configPath);
                    File.Delete(configPath + ".bak");
                }
            }
            return true;
        });
    }

    private sealed class FolderPicker : IFeatureFilePicker
    {
        public IReadOnlyList<string> Paths { get; set; } = [];
        public bool AllowMultiple { get; private set; }

        public Task<IReadOnlyList<string>> PickFoldersAsync(string title, bool allowMultiple,
            CancellationToken cancellationToken = default)
        {
            AllowMultiple = allowMultiple;
            return Task.FromResult(Paths);
        }

        public Task<IReadOnlyList<string>> PickFilesAsync(string title, bool allowMultiple,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConditionalSettings_ToggleSaveAndReopen_UpdateRowsAndReleaseOldSubscriptions(bool initiallyEnabled)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var originalServices = ServiceManager.Services;
            var originalConfigs = ConfigManger.Configs;
            using var provider = new ServiceCollection().BuildServiceProvider();
            ServiceManager.Services = provider;
            var key = "test-settings-visibility-" + Guid.NewGuid().ToString("N");
            var config = new VisibilityConfig { Name = key, Enabled = initiallyEnabled };
            ConfigManger.Configs = new Dictionary<string, ConfigBase> { [key] = config };
            var page = new SettingPage();
            var window = new Window { Content = page, Width = 900, Height = 700 };
            var path = KitopiaPaths.GetConfigFilePath(key);
            try
            {
                page.ChangeConfig(config);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var rows = page.GetLogicalDescendants().OfType<SettingsExpander>().ToDictionary(row => (string)row.Header!);
                var toggle = (ToggleSwitch)rows["Enabled"].Footer!;
                var picker = (ColorPicker)rows["Accent"].Footer!;
                Assert.AreEqual(initiallyEnabled, rows["Accent"].IsVisible);
                Assert.AreEqual(!initiallyEnabled, rows["Fallback"].IsVisible);
                Assert.AreEqual(initiallyEnabled, ((Control)rows["Accent"].Parent!).IsVisible);
                Assert.AreEqual(!initiallyEnabled, ((Control)rows["Fallback"].Parent!).IsVisible);
                Assert.IsFalse(rows["Action"].IsVisible);
                Assert.IsFalse(picker.IsAlphaEnabled);

                foreach (var enabled in new[] { !initiallyEnabled, initiallyEnabled, true })
                {
                    toggle.IsChecked = enabled;
                    Assert.AreEqual(enabled, config.Enabled);
                    Assert.AreEqual(enabled, rows["Accent"].IsVisible);
                    Assert.AreEqual(!enabled, rows["Fallback"].IsVisible);
                    Assert.AreEqual(enabled, ((Control)rows["Accent"].Parent!).IsVisible);
                    Assert.AreEqual(!enabled, ((Control)rows["Fallback"].Parent!).IsVisible);
                }
                await Task.Run(() =>
                {
                    config.ActionsEnabled = true;
                    config.OnConfigChanged(this, nameof(VisibilityConfig.ActionsEnabled), true);
                });
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(rows["Action"].IsVisible);
                picker.Color = Color.Parse("#33AA77");
                Assert.AreEqual("#33AA77", config.Accent);
                page.ChangeConfig(config);
                var restored = JsonSerializer.Deserialize<VisibilityConfig>(File.ReadAllText(path), ConfigManger.DefaultOptions)!;
                Assert.IsTrue(restored.Enabled);
                Assert.AreEqual("#33AA77", restored.Accent);
                restored.Name = key;
                ConfigManger.Configs[key] = restored;
                page.ChangeConfig(restored);
                var restoredRows = page.GetLogicalDescendants().OfType<SettingsExpander>().ToDictionary(row => (string)row.Header!);
                Assert.IsTrue(restoredRows["Accent"].IsVisible);
                Assert.AreEqual(picker.Color, ((ColorPicker)restoredRows["Accent"].Footer!).Color);

                config.OnConfigChanged(this, nameof(VisibilityConfig.Enabled), false);
                Assert.IsTrue(rows["Accent"].IsVisible, "Rebuilding the page must detach old configuration handlers.");
                Assert.IsTrue(restoredRows["Accent"].IsVisible, "Conditions must read only their own configuration instance.");
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
            finally
            {
                try { window.Close(); }
                finally
                {
                    ConfigManger.RemoveConfig(key);
                    ConfigManger.Configs = originalConfigs;
                    ServiceManager.Services = originalServices;
                    File.Delete(path);
                    File.Delete(path + ".bak");
                }
            }
            return true;
        });
    }

    [TestMethod]
    public Task ConditionalSettings_SearchAndCategoryRespectLiveConditions() => HeadlessTest.RunAsync(() =>
    {
        var originalServices = ServiceManager.Services;
        var originalConfigs = ConfigManger.Configs;
        using var provider = new ServiceCollection().BuildServiceProvider();
        var window = new Window { Width = 900, Height = 700 };
        try
        {
            ServiceManager.Services = provider;
            var config = new VisibilityConfig { Name = "test-visibility" };
            ConfigManger.Configs = new() { [config.Name] = config };
            var page = new SettingPage();
            page.LoadAllConfigs();
            window.Content = page;
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var search = page.FindControl<TextBox>("SearchBox")!;
            var empty = page.FindControl<StackPanel>("EmptyResultPanel")!;
            var rows = page.GetLogicalDescendants().OfType<SettingsExpander>().ToDictionary(row => (string)row.Header!);
            var tab = page.FindControl<StackPanel>("CategoryTabsPanel")!.Children.OfType<Button>()
                .Single(button => Equals(button.Tag, "Disabled settings"));
            tab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            search.Text = "Accent";
            Assert.IsTrue(empty.IsVisible);
            config.Enabled = true;
            config.OnConfigChanged(this, nameof(config.Enabled), true);
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(rows["Accent"].IsEffectivelyVisible);
            Assert.IsFalse(empty.IsVisible);
            config.Enabled = false;
            config.OnConfigChanged(this, nameof(config.Enabled), false);
            Assert.IsTrue(empty.IsVisible);
            Assert.IsFalse(rows["Fallback"].IsVisible, "A newly eligible row must still match the query.");
            search.Text = string.Empty;
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(rows["Fallback"].IsEffectivelyVisible);
            Assert.IsFalse(rows["Enabled"].IsEffectivelyVisible, "Clearing search must restore the selected category.");
            Assert.IsFalse(rows["Accent"].IsVisible);
        }
        finally
        {
            try { window.Close(); }
            finally
            {
                ConfigManger.Configs = originalConfigs;
                ServiceManager.Services = originalServices;
            }
        }
    });

    [ConfigName("外观")]
    public sealed class VisibilityConfig : ConfigBase
    {
        [ConfigField("Enabled", "", fieldType: ConfigFieldType.布尔)]
        public bool Enabled;

        [ConfigFieldCategory("Enabled settings")]
        [ConfigField("Accent", "", fieldType: ConfigFieldType.颜色, VisibleWhen = nameof(Enabled))]
        public string Accent = "#0064FA";

        [ConfigFieldCategory("Disabled settings")]
        [ConfigField("Fallback", "", VisibleWhen = nameof(Enabled), VisibleWhenValue = false)]
        public string Fallback = "default";

        public bool ActionsEnabled { get; set; }

        [ConfigFieldCategory("Actions")]
        [ConfigField("Action", "", fieldType: ConfigFieldType.按钮, actionName: "Run", VisibleWhen = nameof(ActionsEnabled))]
        public void Run()
        {
        }
    }

    [TestMethod]
    public async Task LoadAllConfigs_WithPluginConfigs_CategoryTabShowsPluginSettings()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var originalServices = ServiceManager.Services;
            var originalConfigs = ConfigManger.Configs;
            using var provider = new ServiceCollection()
                .AddSingleton<IApplicationService, Kitopia.Desktop.Platform.Windows.ApplicationService>()
                .BuildServiceProvider();
            ServiceManager.Services = provider;
            var pluginKey = "test-plugin-" + Guid.NewGuid().ToString("N");
            var pluginConfig = new TestPluginConfig { Name = pluginKey };
            ConfigManger.Configs = new Dictionary<string, ConfigBase>
            {
                ["KitopiaConfig"] = new KitopiaConfig { Name = "KitopiaConfig" },
                [pluginKey] = pluginConfig
            };

            var page = new SettingPage();
            var window = new Window { Content = page, Width = 900, Height = 700 };
            try
            {
                page.LoadAllConfigs();
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var pluginPill = page.GetLogicalDescendants().OfType<Button>()
                    .FirstOrDefault(btn => Equals(btn.Tag, "Sub Category"));
                Assert.IsNotNull(pluginPill, "The plugin category pill 'Sub Category' must exist.");

                // Click plugin pill
                pluginPill.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                var rows = page.GetLogicalDescendants().OfType<SettingsExpander>().ToDictionary(r => (string)r.Header!);
                Assert.IsTrue(rows.ContainsKey("Plugin Setting 1"));
                Assert.IsTrue(rows["Plugin Setting 1"].IsVisible, "Plugin settings must be visible when selecting the plugin category.");

                // Check update should be under 'more' category
                var morePill = page.GetLogicalDescendants().OfType<Button>()
                    .FirstOrDefault(btn => Equals(btn.Tag, "lang.kitopia.more"));
                Assert.IsNotNull(morePill, "The 'More' category pill must exist.");
                morePill.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(rows.ContainsKey(Lang.Get("lang.kitopia.check_for_updates")));
                Assert.IsTrue(rows[Lang.Get("lang.kitopia.check_for_updates")].IsVisible, "Check for updates must be visible under 'More' category.");

                // Search filtering
                var searchBox = page.GetLogicalDescendants().OfType<TextBox>()
                    .First(tb => tb.Name == "SearchBox");
                searchBox.Text = "Plugin Setting 1";
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(rows["Plugin Setting 1"].IsVisible);

                searchBox.Text = "NonExistentSettingXYZ";
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(rows["Plugin Setting 1"].IsVisible);

                searchBox.Text = string.Empty;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(rows["Plugin Setting 1"].IsVisible);
            }
            finally
            {
                window.Close();
                ConfigManger.Configs = originalConfigs;
                ServiceManager.Services = originalServices;
            }
            return true;
        });
    }

    [ConfigName("测试插件配置")]
    public sealed class TestPluginConfig : ConfigBase
    {
        [ConfigFieldCategory("Sub Category")]
        [ConfigField("Plugin Setting 1", "Description for setting 1", fieldType: ConfigFieldType.布尔)]
        public bool Option1 = true;
    }
}
