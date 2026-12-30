using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.Search.Semantic;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.HotKey;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.ViewModel.Pages.plugin;
using Kitopia.Feature.Localization;
using PluginCore;

namespace Kitopia.Desktop.Features.ViewModel.Pages;

public sealed partial class OnboardingPageViewModel : ObservableObject, IDisposable
{
    public const int TotalSteps = 5;
    private const int HotKeysStep = 1;
    private const int CompanionStep = 3;
    private const int DoneStep = 4;

    private readonly KitopiaConfig _config;
    private readonly IHotKetImpl? _hotKeys;
    private readonly IThemeChange _themeChange;
    private readonly Func<bool, Task> _onCompleteAsync;
    private readonly Func<string, string> _hotKeyNameFormatter;
    private readonly bool _hasSelectionTranslationSupport;
    private readonly Func<bool>? _checkCompanionInstalled;
    private readonly Action? _installCompanion;
    private readonly HashSet<string> _coreUuids;
    private bool _disposed;

    [ObservableProperty] private int _currentStep;
    [ObservableProperty] private string _selectedLanguage;
    [ObservableProperty] private ThemeEnum _selectedTheme;
    [ObservableProperty] private bool _followSystemAccentColor;
    [ObservableProperty] private string _accentColor;
    [ObservableProperty] private bool _mouseCapture;
    [ObservableProperty] private bool _autoStart;
    [ObservableProperty] private bool _preferEarlyStartup;
    [ObservableProperty] private bool _isCompanionInstalled;
    [ObservableProperty] private bool _useEverythingForIndexing;
    [ObservableProperty] private bool _autoStartEverything;
    [ObservableProperty] private bool _canReadClipboard;
    [ObservableProperty] private bool _enableSemanticSearch;
    [ObservableProperty] private bool _isCompleting;
    [ObservableProperty] private int _conflictCount;
    [ObservableProperty] private int _enabledHotKeyCount;

    public OnboardingPageViewModel(
        KitopiaConfig config,
        IHotKetImpl? hotKeys,
        IThemeChange themeChange,
        Func<bool, Task> onCompleteAsync,
        Func<string, string>? hotKeyNameFormatter = null,
        bool hasHotKeySupport = true,
        bool hasAutoStartSupport = true,
        bool hasExplorerContextMenuSupport = true,
        bool hasEverythingSupport = true,
        bool hasSelectionTranslationSupport = true,
        Func<bool>? isCompanionInstalled = null,
        Action? installCompanion = null)
    {
        _config = config;
        _hotKeys = hotKeys;
        _themeChange = themeChange;
        _onCompleteAsync = onCompleteAsync;
        _hotKeyNameFormatter = hotKeyNameFormatter ?? (static name => name);
        HasHotKeySupport = hasHotKeySupport && hotKeys is not null;
        HasAutoStartSupport = hasAutoStartSupport;
        HasExplorerContextMenuSupport = hasExplorerContextMenuSupport;
        HasEverythingSupport = hasEverythingSupport;
        _hasSelectionTranslationSupport = hasSelectionTranslationSupport;
        _checkCompanionInstalled = isCompanionInstalled;
        _installCompanion = installCompanion;

        Languages = Lang.Current.Languages.Prepend(string.Empty).ToArray();
        _selectedLanguage = Lang.Current.Languages.Contains(config.language) ? config.language : string.Empty;
        _selectedTheme = config.themeChoice;
        _followSystemAccentColor = config.followSystemAccentColor;
        _accentColor = string.IsNullOrWhiteSpace(config.accentColor) ? "#0064FA" : config.accentColor;
        _mouseCapture = config.mouseCapture;
        _autoStart = config.autoStart;
        _preferEarlyStartup = config.preferEarlyStartup;
        _useEverythingForIndexing = config.useEverythingForIndexing;
        _autoStartEverything = config.autoStartEverything;
        _canReadClipboard = config.canReadClipboard;
        _enableSemanticSearch = config.enableSemanticSearch;

        _coreUuids = BuildCoreHotKeyList().Select(model => model.UUID).ToHashSet(StringComparer.Ordinal);
        SemanticDependency = new PluginDependencyViewModel(
            PluginReleaseRules.HostBundledSemanticSearchPluginNameSign,
            "[1.0.0,2.0.0)",
            "lang.kitopia.plugins.semantic_features",
            EmbeddingGemmaModelPackage.DisplayName);

        LoadHotKeys();
        RefreshCompanionStatus();

        Lang.Current.PropertyChanged += OnLanguageChanged;
        WeakReferenceMessenger.Default.Register<HotKeyChanged>(this, static (recipient, _) =>
        {
            var vm = (OnboardingPageViewModel)recipient;
            if (Dispatcher.UIThread.CheckAccess()) vm.OnHotKeysChanged();
            else Dispatcher.UIThread.Post(vm.OnHotKeysChanged);
        });
        WeakReferenceMessenger.Default.Register<PluginsReloaded>(this, static (recipient, _) =>
        {
            var vm = (OnboardingPageViewModel)recipient;
            if (Dispatcher.UIThread.CheckAccess()) vm.NotifySemanticDependencyChanged();
            else Dispatcher.UIThread.Post(vm.NotifySemanticDependencyChanged);
        });
    }

    public event Action<int, int>? StepTransitionRequested;

    public IReadOnlyList<string> Languages { get; }
    public bool HasHotKeySupport { get; }
    public bool HasAutoStartSupport { get; }
    public bool ShowPreferEarlyStartup => HasAutoStartSupport && AutoStart;
    public bool HasExplorerContextMenuSupport { get; }
    public bool HasEverythingSupport { get; }

    public ObservableCollection<OnboardingHotKeyItem> CoreHotKeys { get; } = [];
    public ObservableCollection<OnboardingHotKeyItem> PluginHotKeys { get; } = [];
    public ObservableCollection<OnboardingHotKeyItem> ConflictHotKeys { get; } = [];

    public PluginDependencyViewModel SemanticDependency { get; }
    public bool SemanticModelMissing => !SemanticDependency.IsAvailable;
    public bool HasPluginHotKeys => PluginHotKeys.Count > 0;
    public bool HasHotKeyConflicts => ConflictCount > 0;
    public bool HasNoHotKeyConflicts => ConflictCount == 0;

    public bool IsStep0 => CurrentStep == 0;
    public bool IsStep1 => CurrentStep == 1;
    public bool IsStep2 => CurrentStep == 2;
    public bool IsStep3 => CurrentStep == 3;
    public bool IsStep4 => CurrentStep == 4;
    public bool IsStep0Done => CurrentStep > 0;
    public bool IsStep1Done => CurrentStep > 1;
    public bool IsStep2Done => CurrentStep > 2;
    public bool IsStep3Done => CurrentStep > 3;
    public bool CanGoBack => CurrentStep > 0 && !IsCompleting;
    public bool CanSkip => IsNotLastStep && !IsCompleting;
    public bool IsLastStep => CurrentStep == DoneStep;
    public bool IsNotLastStep => CurrentStep < DoneStep;
    public bool IsHotKeyStepBlocked => CurrentStep == HotKeysStep && HasHotKeyConflicts;
    public bool CanGoNext => IsNotLastStep && !IsCompleting && !IsHotKeyStepBlocked;

    public bool IsThemeSystem => SelectedTheme == ThemeEnum.跟随系统;
    public bool IsThemeLight => SelectedTheme == ThemeEnum.浅色;
    public bool IsThemeDark => SelectedTheme == ThemeEnum.深色;

    private int DisplayedTotalSteps => HasExplorerContextMenuSupport ? TotalSteps : TotalSteps - 1;
    private int DisplayedStepNumber => !HasExplorerContextMenuSupport && CurrentStep > CompanionStep
        ? CurrentStep
        : CurrentStep + 1;

    public string StepCounterText => Lang.Format("lang.kitopia.onboarding.step_counter", DisplayedStepNumber, DisplayedTotalSteps);

    public string ConflictBannerText => Lang.Format("lang.kitopia.onboarding.step_hotkeys_conflict_banner", ConflictCount);

    public string SummaryThemeText => SelectedTheme switch
    {
        ThemeEnum.深色 => Lang.Get("lang.kitopia.dark"),
        ThemeEnum.浅色 => Lang.Get("lang.kitopia.light"),
        _ => Lang.Get("lang.kitopia.system_default")
    };

    public string SummaryAccentColorText => FollowSystemAccentColor
        ? Lang.Get("lang.kitopia.use_system_accent_color")
        : string.IsNullOrWhiteSpace(AccentColor)
            ? (string.IsNullOrWhiteSpace(_config.accentColor) ? "#0064FA" : _config.accentColor)
            : AccentColor;

    public string SummaryLanguageText => string.IsNullOrEmpty(SelectedLanguage)
        ? Lang.Get("lang.kitopia.system_default")
        : System.Globalization.CultureInfo.GetCultureInfo(SelectedLanguage).NativeName;

    public string SummarySemanticStatusText => SemanticDependency.IsAvailable
        ? Lang.Get("lang.kitopia.plugins.dependency_ready")
        : Lang.Get("lang.kitopia.onboarding.semantic_deferred");

    public string SummaryHotKeyText => ConflictCount > 0
        ? Lang.Format("lang.kitopia.onboarding.summary_hotkeys_with_conflicts", EnabledHotKeyCount, ConflictCount)
        : Lang.Format("lang.kitopia.onboarding.summary_hotkeys_ready", EnabledHotKeyCount);

    partial void OnCurrentStepChanged(int oldValue, int newValue)
    {
        if (!HasExplorerContextMenuSupport && newValue == CompanionStep)
        {
            CurrentStep = oldValue >= DoneStep ? CompanionStep - 1 : DoneStep;
            return;
        }

        OnPropertyChanged(nameof(IsStep0));
        OnPropertyChanged(nameof(IsStep1));
        OnPropertyChanged(nameof(IsStep2));
        OnPropertyChanged(nameof(IsStep3));
        OnPropertyChanged(nameof(IsStep4));
        OnPropertyChanged(nameof(IsStep0Done));
        OnPropertyChanged(nameof(IsStep1Done));
        OnPropertyChanged(nameof(IsStep2Done));
        OnPropertyChanged(nameof(IsStep3Done));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanSkip));
        OnPropertyChanged(nameof(IsLastStep));
        OnPropertyChanged(nameof(IsNotLastStep));
        OnPropertyChanged(nameof(IsHotKeyStepBlocked));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(StepCounterText));
        NextStepCommand.NotifyCanExecuteChanged();

        if (newValue is HotKeysStep or DoneStep)
        {
            RefreshHotKeyStatuses();
        }
        else if (newValue == CompanionStep)
        {
            RefreshCompanionStatus();
        }

        StepTransitionRequested?.Invoke(oldValue, newValue);
    }

    partial void OnSelectedLanguageChanged(string value)
    {
        if (_config.language == value) return;
        _config.language = value;
        Lang.Current.UseLanguage(value);
        _config.OnConfigChanged(this, nameof(KitopiaConfig.language), value);
        OnPropertyChanged(nameof(SummaryLanguageText));
    }

    partial void OnSelectedThemeChanged(ThemeEnum value)
    {
        _config.themeChoice = value;
        switch (value)
        {
            case ThemeEnum.跟随系统:
                _themeChange.followSys(true);
                break;
            case ThemeEnum.深色:
                _themeChange.followSys(false);
                _themeChange.changeTo("theme_dark");
                break;
            case ThemeEnum.浅色:
                _themeChange.followSys(false);
                _themeChange.changeTo("theme_light");
                break;
        }

        OnPropertyChanged(nameof(IsThemeSystem));
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(IsThemeDark));
        OnPropertyChanged(nameof(SummaryThemeText));
    }

    partial void OnFollowSystemAccentColorChanged(bool value)
    {
        _config.followSystemAccentColor = value;
        _themeChange.SetAccentColor(value, string.IsNullOrWhiteSpace(_config.accentColor) ? "#0064FA" : _config.accentColor);
        OnPropertyChanged(nameof(SummaryAccentColorText));
    }

    partial void OnAccentColorChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        _config.accentColor = value;
        if (!FollowSystemAccentColor)
        {
            OnPropertyChanged(nameof(SummaryAccentColorText));
            _themeChange.SetAccentColor(false, value);
        }
    }

    partial void OnMouseCaptureChanged(bool value) => _config.mouseCapture = value;
    partial void OnAutoStartChanged(bool value)
    {
        _config.autoStart = value;
        OnPropertyChanged(nameof(ShowPreferEarlyStartup));
    }
    partial void OnPreferEarlyStartupChanged(bool value) => _config.preferEarlyStartup = value;
    partial void OnUseEverythingForIndexingChanged(bool value) => _config.useEverythingForIndexing = value;
    partial void OnAutoStartEverythingChanged(bool value) => _config.autoStartEverything = value;
    partial void OnCanReadClipboardChanged(bool value) => _config.canReadClipboard = value;
    partial void OnEnableSemanticSearchChanged(bool value) => _config.enableSemanticSearch = value;

    partial void OnConflictCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasHotKeyConflicts));
        OnPropertyChanged(nameof(HasNoHotKeyConflicts));
        OnPropertyChanged(nameof(IsHotKeyStepBlocked));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(ConflictBannerText));
        OnPropertyChanged(nameof(SummaryHotKeyText));
        NextStepCommand.NotifyCanExecuteChanged();
    }

    partial void OnEnabledHotKeyCountChanged(int value)
    {
        OnPropertyChanged(nameof(SummaryHotKeyText));
    }

    partial void OnIsCompletingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanSkip));
        OnPropertyChanged(nameof(CanGoNext));
        NextStepCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void SelectTheme(ThemeEnum theme) => SelectedTheme = theme;

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void NextStep()
    {
        if (!CanGoNext) return;
        var next = CurrentStep + 1;
        if (!HasExplorerContextMenuSupport && next == CompanionStep)
            next = DoneStep;
        CurrentStep = next;
    }

    [RelayCommand]
    private void PreviousStep()
    {
        if (CurrentStep <= 0) return;
        var previous = CurrentStep - 1;
        if (!HasExplorerContextMenuSupport && previous == CompanionStep)
            previous = CompanionStep - 1;
        CurrentStep = previous;
    }

    [RelayCommand]
    private void JumpToHotKeys() => CurrentStep = 1;

    [RelayCommand]
    private void InstallCompanion() => _installCompanion?.Invoke();

    public void RefreshCompanionStatus()
    {
        if (!HasExplorerContextMenuSupport || _disposed) return;
        IsCompanionInstalled = _checkCompanionInstalled?.Invoke() == true;
    }

    [RelayCommand]
    private void EditHotKey(OnboardingHotKeyItem? item)
    {
        if (item is null || _hotKeys is null) return;
        _hotKeys.RequestUserModify(item.Model.UUID);
    }

    [RelayCommand]
    private void ToggleHotKey(OnboardingHotKeyItem? item)
    {
        if (item is null || _hotKeys is null) return;
        var enabling = !item.Model.IsEnabled;
        var candidate = new HotKeyModel(item.Model) { IsEnabled = enabling };
        var result = !enabling
            ? _hotKeys.UnRegisterWithResult(item.Model.UUID)
            : _hotKeys.CheckAvailability(candidate)
                ? _hotKeys.ModifyWithResult(candidate)
                : HotKeyEditResult.RegistrationFailed;
        if (result == HotKeyEditResult.SaveFailed)
        {
            _hotKeys.RequestUserModify(item.Model.UUID,
                Lang.Get("lang.kitopia.messages.failed_to_save_the_configuration_recent_changes_may_not_be_written_check_the_logs"),
                enableOnSave: enabling);
            return;
        }
        if (enabling && result == HotKeyEditResult.RegistrationFailed)
            _hotKeys.RequestUserModify(item.Model.UUID);
        else
            RefreshHotKeyStatuses();
    }

    [RelayCommand]
    private void RefreshHotKeyStatuses()
    {
        if (_disposed) return;

        SyncPluginHotKeys();

        var conflicts = 0;
        var enabled = 0;
        ConflictHotKeys.Clear();

        foreach (var item in CoreHotKeys.Concat(PluginHotKeys))
        {
            item.Refresh(_hotKeys, _hotKeyNameFormatter);
            if (item.IsEnabled) enabled++;
            if (item.IsConflict)
            {
                conflicts++;
                ConflictHotKeys.Add(item);
            }
        }

        EnabledHotKeyCount = enabled;
        ConflictCount = conflicts;
    }

    [RelayCommand]
    private Task CompleteAsync() => FinishAsync(showConflictSummary: true);

    [RelayCommand]
    private Task SkipAsync() => FinishAsync(showConflictSummary: true);

    private async Task FinishAsync(bool showConflictSummary)
    {
        if (IsCompleting) return;
        IsCompleting = true;
        try
        {
            await _onCompleteAsync(showConflictSummary);
        }
        finally
        {
            IsCompleting = false;
        }
    }

    private List<HotKeyModel> BuildCoreHotKeyList()
    {
        var items = new List<HotKeyModel>
        {
            _config.searchHotKey,
            _config.screenShotHotKey,
            _config.topMostWindowHotKey
        };

        if (_hasSelectionTranslationSupport)
        {
            items.Add(_config.selectionTranslationHotKey);
            items.Add(_config.selectionTranslationAutoHotKey);
        }

        items.Add(_config.mouseHotkey);
        items.Add(_config.explorerSearchHotKey);
        items.Add(_config.quickMenuHotKey);
        return items;
    }

    private void LoadHotKeys()
    {
        CoreHotKeys.Clear();
        foreach (var model in BuildCoreHotKeyList())
        {
            CoreHotKeys.Add(new OnboardingHotKeyItem(model, isPluginHotKey: false));
        }

        SyncPluginHotKeys();
        RefreshHotKeyStatuses();
    }

    private void SyncPluginHotKeys()
    {
        if (_hotKeys is null)
        {
            PluginHotKeys.Clear();
            OnPropertyChanged(nameof(HasPluginHotKeys));
            return;
        }

        var currentPluginModels = _hotKeys.GetAllRegistered()
            .Where(model => !_coreUuids.Contains(model.UUID))
            .OrderBy(model => model.MainName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var existingById = PluginHotKeys.ToDictionary(item => item.Model.UUID, StringComparer.Ordinal);
        var targetIds = currentPluginModels.Select(model => model.UUID).ToHashSet(StringComparer.Ordinal);

        for (var i = PluginHotKeys.Count - 1; i >= 0; i--)
        {
            if (!targetIds.Contains(PluginHotKeys[i].Model.UUID))
                PluginHotKeys.RemoveAt(i);
        }

        foreach (var model in currentPluginModels)
        {
            if (!existingById.TryGetValue(model.UUID, out var existing))
                PluginHotKeys.Add(new OnboardingHotKeyItem(model, isPluginHotKey: true));
            else if (!ReferenceEquals(existing.Model, model))
                PluginHotKeys[PluginHotKeys.IndexOf(existing)] = new OnboardingHotKeyItem(model, isPluginHotKey: true);
        }

        OnPropertyChanged(nameof(HasPluginHotKeys));
    }

    private void OnHotKeysChanged()
    {
        if (_disposed) return;
        RefreshHotKeyStatuses();
    }

    private void NotifySemanticDependencyChanged()
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(SemanticModelMissing));
        OnPropertyChanged(nameof(SummarySemanticStatusText));
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Lang.Keys)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(StepCounterText));
            OnPropertyChanged(nameof(ConflictBannerText));
            OnPropertyChanged(nameof(SummaryThemeText));
            OnPropertyChanged(nameof(SummaryAccentColorText));
            OnPropertyChanged(nameof(SummaryLanguageText));
            OnPropertyChanged(nameof(SummarySemanticStatusText));
            OnPropertyChanged(nameof(SummaryHotKeyText));
            RefreshHotKeyStatuses();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Lang.Current.PropertyChanged -= OnLanguageChanged;
        WeakReferenceMessenger.Default.UnregisterAll(this);
        SemanticDependency.Dispose();
    }
}
