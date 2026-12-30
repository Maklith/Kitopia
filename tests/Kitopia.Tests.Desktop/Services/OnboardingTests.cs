using System.Reflection;
using System.Text.Json;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.ViewModel.Main;
using Kitopia.Desktop.Features.ViewModel.Pages;
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Desktop.Services;
using Kitopia.Feature.Localization;
using PluginCore;
using PluginCore.Config;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class OnboardingTests
{
    [TestMethod]
    public void KitopiaConfig_NewInstance_DefaultsFirstRunSetupToPending()
    {
        var config = new KitopiaConfig();
        Assert.IsFalse(config.hasCompletedFirstRunSetup);
        Assert.AreEqual(6, config.CurrentConfigVersion);
    }

    [TestMethod]
    public void MigrateConfig_LegacyConfigWithoutFirstRunFlag_MarksCompleted()
    {
        const string json = """{"ConfigVersion":5,"language":"zh-CN"}""";
        using var document = JsonDocument.Parse(json);
        var config = document.RootElement.Deserialize<KitopiaConfig>(ConfigManger.DefaultOptions)!;

        ConfigManger.MigrateConfig(document.RootElement, config);

        Assert.IsTrue(config.hasCompletedFirstRunSetup);
        Assert.AreEqual(config.CurrentConfigVersion, config.ConfigVersion);
    }

    [TestMethod]
    public void MigrateConfig_ExplicitPendingFlag_PreservesFalse()
    {
        const string json = """{"ConfigVersion":6,"hasCompletedFirstRunSetup":false}""";
        using var document = JsonDocument.Parse(json);
        var config = document.RootElement.Deserialize<KitopiaConfig>(ConfigManger.DefaultOptions)!;

        ConfigManger.MigrateConfig(document.RootElement, config);

        Assert.IsFalse(config.hasCompletedFirstRunSetup);
    }

    [TestMethod]
    public void NavigationService_OnboardingRoute_DoesNotEnterBackHistory()
    {
        var navigation = new NavigationService();
        Assert.IsTrue(navigation.Navigate("onboarding").Success);
        Assert.AreEqual("onboarding", navigation.CurrentPageRoute);
        Assert.IsTrue(navigation.Navigate("home").Success);
        Assert.AreEqual("home", navigation.CurrentPageRoute);
        Assert.IsFalse(navigation.CanGoBack);
    }

    [TestMethod]
    public void OnboardingHotKeyItem_EnabledUnsetKey_IsNotReportedAsConflict()
    {
        var model = new HotKeyModel
        {
            MainName = "Kitopia",
            Name = "Unset Key",
            IsEnabled = true,
            SelectKey = EKey.未设置
        };
        var item = new OnboardingHotKeyItem(model, isPluginHotKey: false);
        var hotKeys = new StubHotKeyImpl([model], conflictingUuids: [model.UUID]);

        item.Refresh(hotKeys, static name => name);

        Assert.IsTrue(item.IsUnset);
        Assert.IsFalse(item.IsConflict);
        Assert.IsFalse(item.IsAvailable);
        Assert.IsFalse(item.ShowDisabledBadge);
        Assert.AreEqual(Lang.Get("lang.kitopia.not_set"), item.StatusText);

        model.IsEnabled = false;
        item.Refresh(hotKeys, static name => name);
        Assert.IsTrue(item.IsUnset);
        Assert.IsFalse(item.ShowDisabledBadge);
    }

    [TestMethod]
    public void OnboardingPageViewModel_ShowPreferEarlyStartup_RequiresAutoStartSupport()
    {
        var config = new KitopiaConfig { autoStart = true };
        using var viewModel = new OnboardingPageViewModel(
            config,
            hotKeys: null,
            new StubThemeChange(),
            static _ => Task.CompletedTask,
            hasHotKeySupport: false,
            hasAutoStartSupport: false);

        Assert.IsFalse(viewModel.HasHotKeySupport);
        Assert.IsFalse(viewModel.ShowPreferEarlyStartup);
    }

    [TestMethod]
    public void OnboardingPageViewModel_SyncPluginHotKeys_ReplacesReloadedInstanceWithSameUuid()
    {
        var config = new KitopiaConfig();
        var original = new HotKeyModel
        {
            UUID = "plugin-reload-uuid",
            MainName = "KitopiaEx",
            Name = "First",
            IsEnabled = true,
            IsSelectCtrl = true,
            SelectKey = EKey.D
        };
        var replaced = new HotKeyModel
        {
            UUID = "plugin-reload-uuid",
            MainName = "KitopiaEx",
            Name = "Second",
            IsEnabled = true,
            IsSelectCtrl = true,
            SelectKey = EKey.E
        };
        var models = new List<HotKeyModel> { original };
        var hotKeys = new DynamicStubHotKeyImpl(models);

        using var viewModel = new OnboardingPageViewModel(
            config,
            hotKeys,
            new StubThemeChange(),
            static _ => Task.CompletedTask);

        Assert.AreSame(original, viewModel.PluginHotKeys.Single().Model);

        models[0] = replaced;
        viewModel.RefreshHotKeyStatusesCommand.Execute(null);

        Assert.AreSame(replaced, viewModel.PluginHotKeys.Single().Model);
    }

    [TestMethod]
    public async Task HotKeyImpl_FirstRunPending_UnRegisterAndModifyKeepDeferredState()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var originalConfigs = ConfigManger.Configs;
            var config = new KitopiaConfig { hasCompletedFirstRunSetup = false };
            ConfigManger.Configs = new Dictionary<string, ConfigBase> { ["KitopiaConfig"] = config };
            var hotKeys = new HotKeyImpl();
            var model = new HotKeyModel
            {
                UUID = $"deferred-test-{Guid.NewGuid():N}",
                MainName = "Kitopia",
                Name = "Deferred Test",
                IsEnabled = true,
                IsSelectCtrl = true,
                IsSelectAlt = true,
                SelectKey = EKey.Z,
                IgnoreTextInput = true
            };
            var table = (System.Collections.IDictionary)typeof(HotKeyImpl)
                .GetField("HotKeys", BindingFlags.Static | BindingFlags.NonPublic)!
                .GetValue(null)!;
            try
            {
                Assert.IsTrue(hotKeys.RegisterDeferred(model, static _ => { }));
                Assert.IsTrue(hotKeys.UnRegister(model.UUID));
                var candidate = new HotKeyModel(model) { IsEnabled = true, SelectKey = EKey.X };
                Assert.IsTrue(hotKeys.Modify(candidate));

                var entry = table[model.UUID]!;
                var isDeferred = (bool)entry.GetType().GetField("IsDeferred")!.GetValue(entry)!;
                var id = (int)entry.GetType().GetField("Id")!.GetValue(entry)!;
                Assert.IsTrue(isDeferred);
                Assert.AreEqual(-1, id);
            }
            finally
            {
                table.Remove(model.UUID);
                ConfigManger.Configs = originalConfigs;
            }
            await Task.CompletedTask;
        });
    }

    [TestMethod]
    public void MainWindowViewModel_OnboardingRoute_HidesShellChromeAndIndexingNotice()
    {
        var navigation = new NavigationService();
        var viewModel = new MainWindowViewModel(navigation)
        {
            IsIndexing = true
        };

        Assert.IsTrue(viewModel.ShowIndexingNotice);
        Assert.IsTrue(navigation.Navigate("onboarding").Success);
        Assert.IsTrue(viewModel.IsOnboarding);
        Assert.IsFalse(viewModel.ShowIndexingNotice);

        Assert.IsTrue(navigation.Navigate("home").Success);
        Assert.IsFalse(viewModel.IsOnboarding);
        Assert.IsTrue(viewModel.ShowIndexingNotice);
    }

    [TestMethod]
    public async Task OnboardingPageViewModel_ChecksConflictsIncludingPlugins_AndCompletesCleanly()
    {
        var config = new KitopiaConfig();
        var pluginHotKey = new HotKeyModel
        {
            MainName = "KitopiaEx",
            Name = "Quick Translate",
            IsEnabled = true,
            IsSelectCtrl = true,
            IsSelectAlt = true,
            SelectKey = EKey.D
        };
        var hotKeys = new StubHotKeyImpl(
            [config.screenShotHotKey, pluginHotKey],
            conflictingUuids: [config.screenShotHotKey.UUID, pluginHotKey.UUID]);
        var theme = new StubThemeChange();
        bool? completedWithSummary = null;
        var originalLanguage = Lang.Current.Language;

        try
        {
            using var viewModel = new OnboardingPageViewModel(
                config,
                hotKeys,
                theme,
                showSummary =>
                {
                    completedWithSummary = showSummary;
                    return Task.CompletedTask;
                },
                static name => name);

            Assert.IsTrue(viewModel.HasPluginHotKeys);
            Assert.AreEqual(1, viewModel.PluginHotKeys.Count);
            Assert.AreEqual(2, viewModel.ConflictCount);
            Assert.IsTrue(viewModel.HasHotKeyConflicts);

            var changedProperties = new List<string?>();
            var canExecuteChangedCount = 0;
            viewModel.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);
            viewModel.NextStepCommand.CanExecuteChanged += (_, _) => canExecuteChangedCount++;

            hotKeys.CheckCount = 0;
            Assert.IsTrue(viewModel.CanGoNext);
            Assert.IsFalse(viewModel.IsHotKeyStepBlocked);
            viewModel.NextStepCommand.Execute(null);
            Assert.AreEqual(1, viewModel.CurrentStep);
            var expectedChecks = viewModel.CoreHotKeys.Count(item => item.IsEnabled) +
                                 viewModel.PluginHotKeys.Count(item => item.IsEnabled);
            Assert.AreEqual(expectedChecks, hotKeys.CheckCount);

            // Step 1 cannot advance while any hotkey has a conflict, while Skip stays available.
            Assert.IsTrue(viewModel.IsHotKeyStepBlocked);
            Assert.IsFalse(viewModel.CanGoNext);
            Assert.IsFalse(viewModel.NextStepCommand.CanExecute(null));
            Assert.IsTrue(viewModel.SkipCommand.CanExecute(null));
            CollectionAssert.Contains(changedProperties, nameof(OnboardingPageViewModel.IsHotKeyStepBlocked));
            CollectionAssert.Contains(changedProperties, nameof(OnboardingPageViewModel.CanGoNext));
            Assert.IsGreaterThan(0, canExecuteChangedCount);
            viewModel.NextStepCommand.Execute(null);
            Assert.AreEqual(1, viewModel.CurrentStep);

            var conflictingItem = viewModel.ConflictHotKeys.First(item => item.Model.UUID == config.screenShotHotKey.UUID);
            viewModel.EditHotKeyCommand.Execute(conflictingItem);
            Assert.AreEqual(config.screenShotHotKey.UUID, hotKeys.LastModifyRequestedUuid);

            viewModel.ToggleHotKeyCommand.Execute(conflictingItem);
            Assert.IsFalse(config.screenShotHotKey.IsEnabled);
            Assert.AreEqual(1, viewModel.ConflictCount);
            Assert.IsFalse(viewModel.CanGoNext);

            // Re-enabling a still-conflicting hotkey routes straight to the editor without throwing.
            hotKeys.LastModifyRequestedUuid = null;
            viewModel.ToggleHotKeyCommand.Execute(conflictingItem);
            Assert.AreEqual(config.screenShotHotKey.UUID, hotKeys.LastModifyRequestedUuid);

            // Resolving the remaining conflict unblocks Next and notifies observers.
            changedProperties.Clear();
            var previousCanExecuteChangedCount = canExecuteChangedCount;
            var remainingConflict = viewModel.ConflictHotKeys.Single();
            viewModel.ToggleHotKeyCommand.Execute(remainingConflict);
            Assert.AreEqual(0, viewModel.ConflictCount);
            Assert.IsFalse(viewModel.IsHotKeyStepBlocked);
            Assert.IsTrue(viewModel.CanGoNext);
            Assert.IsTrue(viewModel.NextStepCommand.CanExecute(null));
            CollectionAssert.Contains(changedProperties, nameof(OnboardingPageViewModel.IsHotKeyStepBlocked));
            CollectionAssert.Contains(changedProperties, nameof(OnboardingPageViewModel.CanGoNext));
            Assert.IsGreaterThan(previousCanExecuteChangedCount, canExecuteChangedCount);
            viewModel.NextStepCommand.Execute(null);
            Assert.AreEqual(2, viewModel.CurrentStep);

            // Conflicts on Step 2 must not block advancing to Step 3.
            pluginHotKey.IsEnabled = true;
            viewModel.RefreshHotKeyStatusesCommand.Execute(null);
            Assert.AreEqual(1, viewModel.ConflictCount);
            Assert.IsFalse(viewModel.IsHotKeyStepBlocked);
            Assert.IsTrue(viewModel.CanGoNext);

            await viewModel.CompleteCommand.ExecuteAsync(null);
            Assert.AreEqual(true, completedWithSummary);
        }
        finally
        {
            Lang.Current.UseLanguage(originalLanguage);
        }
    }

    [TestMethod]
    public void OnboardingPageViewModel_AccentColor_FollowSystemAndCustomAreMutuallyExclusive()
    {
        var config = new KitopiaConfig
        {
            followSystemAccentColor = false,
            accentColor = "#0064FA"
        };
        var theme = new StubThemeChange();
        using var viewModel = new OnboardingPageViewModel(
            config,
            hotKeys: null,
            theme,
            static _ => Task.CompletedTask,
            hasHotKeySupport: false);

        var summaryAccentChangedCount = 0;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OnboardingPageViewModel.SummaryAccentColorText))
                summaryAccentChangedCount++;
        };

        viewModel.AccentColor = "#FF5500";
        Assert.AreEqual("#FF5500", config.accentColor);
        Assert.AreEqual("#FF5500", viewModel.SummaryAccentColorText);
        Assert.AreEqual(1, summaryAccentChangedCount);
        Assert.AreEqual((false, "#FF5500"), theme.LastAccentCall);

        viewModel.FollowSystemAccentColor = true;
        Assert.IsTrue(config.followSystemAccentColor);
        Assert.AreEqual(Lang.Get("lang.kitopia.use_system_accent_color"), viewModel.SummaryAccentColorText);
        Assert.AreEqual(2, summaryAccentChangedCount);
        Assert.AreEqual((true, "#FF5500"), theme.LastAccentCall);

        theme.LastAccentCall = null;
        viewModel.AccentColor = "#11AA22";
        Assert.AreEqual("#11AA22", config.accentColor);
        Assert.AreEqual(Lang.Get("lang.kitopia.use_system_accent_color"), viewModel.SummaryAccentColorText);
        Assert.AreEqual(2, summaryAccentChangedCount);
        Assert.IsNull(theme.LastAccentCall);

        viewModel.FollowSystemAccentColor = false;
        Assert.IsFalse(config.followSystemAccentColor);
        Assert.AreEqual("#11AA22", viewModel.SummaryAccentColorText);
        Assert.AreEqual(3, summaryAccentChangedCount);
        Assert.AreEqual((false, "#11AA22"), theme.LastAccentCall);

        theme.LastAccentCall = null;
        viewModel.AccentColor = "   ";
        Assert.AreEqual("#11AA22", config.accentColor);
        Assert.AreEqual("#11AA22", viewModel.SummaryAccentColorText);
        Assert.AreEqual(3, summaryAccentChangedCount);
        Assert.IsNull(theme.LastAccentCall);
    }

    [TestMethod]
    public void OnboardingPageViewModel_CompanionInstallAndStatusRefresh()
    {
        var installed = false;
        var installClicks = 0;
        var config = new KitopiaConfig();
        using var viewModel = new OnboardingPageViewModel(
            config,
            hotKeys: null,
            new StubThemeChange(),
            static _ => Task.CompletedTask,
            hasHotKeySupport: false,
            hasExplorerContextMenuSupport: true,
            isCompanionInstalled: () => installed,
            installCompanion: () => installClicks++);

        Assert.IsFalse(viewModel.IsCompanionInstalled);
        viewModel.InstallCompanionCommand.Execute(null);
        Assert.AreEqual(1, installClicks);

        installed = true;
        viewModel.CurrentStep = 2;
        Assert.IsFalse(viewModel.IsCompanionInstalled);
        viewModel.NextStepCommand.Execute(null);
        Assert.AreEqual(3, viewModel.CurrentStep);
        Assert.AreEqual(Lang.Format("lang.kitopia.onboarding.step_counter", 4, 5), viewModel.StepCounterText);
        Assert.IsTrue(viewModel.IsCompanionInstalled);
        viewModel.NextStepCommand.Execute(null);
        Assert.AreEqual(4, viewModel.CurrentStep);
        Assert.IsTrue(viewModel.IsLastStep);
        Assert.AreEqual(Lang.Format("lang.kitopia.onboarding.step_counter", 5, 5), viewModel.StepCounterText);
    }

    [TestMethod]
    public void OnboardingPageViewModel_WithoutExplorerContextMenuSupport_SkipsCompanionStep()
    {
        var config = new KitopiaConfig();
        using var viewModel = new OnboardingPageViewModel(
            config,
            hotKeys: null,
            new StubThemeChange(),
            static _ => Task.CompletedTask,
            hasHotKeySupport: false,
            hasExplorerContextMenuSupport: false);

        viewModel.CurrentStep = 2;
        Assert.AreEqual(Lang.Format("lang.kitopia.onboarding.step_counter", 3, 4), viewModel.StepCounterText);

        viewModel.NextStepCommand.Execute(null);
        Assert.AreEqual(4, viewModel.CurrentStep);
        Assert.IsTrue(viewModel.IsLastStep);
        Assert.AreEqual(Lang.Format("lang.kitopia.onboarding.step_counter", 4, 4), viewModel.StepCounterText);

        viewModel.PreviousStepCommand.Execute(null);
        Assert.AreEqual(2, viewModel.CurrentStep);
        Assert.AreEqual(Lang.Format("lang.kitopia.onboarding.step_counter", 3, 4), viewModel.StepCounterText);

        viewModel.CurrentStep = 3;
        Assert.AreEqual(4, viewModel.CurrentStep);
        Assert.AreEqual(Lang.Format("lang.kitopia.onboarding.step_counter", 4, 4), viewModel.StepCounterText);

        viewModel.CurrentStep = 3;
        Assert.AreEqual(2, viewModel.CurrentStep);
        Assert.AreEqual(Lang.Format("lang.kitopia.onboarding.step_counter", 3, 4), viewModel.StepCounterText);
    }

    [TestMethod]
    public async Task NavigationService_ShowMainWindow_Onboarding_RestoresAndCentersWindow()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var navigation = new NavigationService();
            Assert.IsTrue(navigation.Navigate("onboarding").Success);
            var window = new Avalonia.Controls.Window
            {
                WindowState = Avalonia.Controls.WindowState.Minimized,
                Position = new Avalonia.PixelPoint(0, 0),
                MinWidth = 480,
                MinHeight = 460
            };
            try
            {
                var result = navigation.ShowMainWindow(window);
                Assert.IsTrue(result.Success);
                Assert.IsTrue(window.IsVisible);
                Assert.AreEqual(Avalonia.Controls.WindowState.Normal, window.WindowState);

                var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
                var scale = screen?.Scaling > 0 ? screen.Scaling : 1.0;
                var workArea = screen?.WorkingArea ?? new Avalonia.PixelRect(0, 0, 1280, 720);
                var expectedX = workArea.X + Math.Max(0, (int)((workArea.Width - window.Width * scale) / 2));
                var expectedY = workArea.Y + Math.Max(0, (int)((workArea.Height - window.Height * scale) / 2));
                Assert.AreEqual(new Avalonia.PixelPoint(expectedX, expectedY), window.Position);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private sealed class StubHotKeyImpl(IEnumerable<HotKeyModel> models, IEnumerable<string> conflictingUuids) : IHotKetImpl
    {
        private readonly List<HotKeyModel> _models = models.ToList();
        private readonly HashSet<string> _conflicts = conflictingUuids.ToHashSet(StringComparer.Ordinal);

        public int CheckCount { get; set; }
        public string? LastModifyRequestedUuid { get; set; }

        public void Init() { }
        public void StartHook() { }
        public bool Register(HotKeyModel hotKeyModel, Action<HotKeyModel> rallBack, bool initHotKey = true) => true;
        public bool CheckAvailability(HotKeyModel hotKeyModel)
        {
            CheckCount++;
            return !_conflicts.Contains(hotKeyModel.UUID);
        }
        public bool HasConflict(string uuid) => _conflicts.Contains(uuid);
        public bool UnRegister(string uuid)
        {
            var model = _models.FirstOrDefault(m => m.UUID == uuid);
            if (model is not null) model.IsEnabled = false;
            return true;
        }
        public bool Remove(string uuid) => true;
        public bool RequestUserModify(string uuid)
        {
            LastModifyRequestedUuid = uuid;
            return true;
        }
        public bool Modify(HotKeyModel hotKeyModel) => !_conflicts.Contains(hotKeyModel.UUID);
        public HotKeyModel? GetByUuid(string uuid) => _models.FirstOrDefault(m => m.UUID == uuid);
        public bool IsActive(string uuid) => GetByUuid(uuid)?.IsEnabled == true;
        public IEnumerable<HotKeyModel> GetAllRegistered() => _models;
    }

    private sealed class DynamicStubHotKeyImpl(List<HotKeyModel> models) : IHotKetImpl
    {
        public void Init() { }
        public void StartHook() { }
        public bool Register(HotKeyModel hotKeyModel, Action<HotKeyModel> rallBack, bool initHotKey = true) => true;
        public bool UnRegister(string uuid) => true;
        public bool Remove(string uuid) => true;
        public bool RequestUserModify(string uuid) => true;
        public bool Modify(HotKeyModel hotKeyModel) => true;
        public HotKeyModel? GetByUuid(string uuid) => models.FirstOrDefault(m => m.UUID == uuid);
        public bool IsActive(string uuid) => GetByUuid(uuid)?.IsEnabled == true;
        public IEnumerable<HotKeyModel> GetAllRegistered() => models;
    }

    private sealed class StubThemeChange : IThemeChange
    {
        public (bool FollowSystem, string HexColor)? LastAccentCall { get; set; }

        public void followSys(bool follow) { }
        public void changeTo(string themeName) { }
        public void changeAnother() { }
        public bool isDark() => false;
        public void SetAccentColor(bool followSystem, string hexColor) => LastAccentCall = (followSystem, hexColor);
    }
}
