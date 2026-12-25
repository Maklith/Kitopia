using CommunityToolkit.Mvvm.ComponentModel;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Localization;
using PluginCore;

namespace Kitopia.Desktop.Features.ViewModel.Pages;

public sealed partial class OnboardingHotKeyItem : ObservableObject
{
    public OnboardingHotKeyItem(HotKeyModel model, bool isPluginHotKey)
    {
        Model = model;
        IsPluginHotKey = isPluginHotKey;
    }

    public HotKeyModel Model { get; }
    public bool IsPluginHotKey { get; }
    public string SignName => Model.SignName;
    public bool IsMouseHotKey => Model.Type == HotKeyType.Mouse;

    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private string _scopeDescription = string.Empty;
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private bool _isConflict;
    [ObservableProperty] private bool _isAvailable;
    [ObservableProperty] private bool _showCtrl;
    [ObservableProperty] private bool _showWin;
    [ObservableProperty] private bool _showShift;
    [ObservableProperty] private bool _showAlt;
    [ObservableProperty] private bool _showKeyName;
    [ObservableProperty] private string _keyName = string.Empty;
    [ObservableProperty] private bool _isUnset;

    public bool ShowDisabledBadge => !IsEnabled && !IsUnset;

    public string StatusText => IsUnset && IsEnabled
        ? Lang.Get("lang.kitopia.not_set")
        : IsConflict
            ? Lang.Get("lang.kitopia.hotkey_conflict_badge")
            : IsEnabled
                ? Lang.Get("lang.kitopia.onboarding.hotkey_ready")
                : Lang.Get("lang.kitopia.deactivated");

    public void Refresh(IHotKetImpl? hotKeys, Func<string, string> nameFormatter)
    {
        DisplayName = nameFormatter(Model.SignName);
        ScopeDescription = HotKeyDisplay.ScopeDescription(Model);
        IsEnabled = Model.IsEnabled;

        if (Model.Type == HotKeyType.Mouse)
        {
            ShowCtrl = ShowWin = ShowShift = ShowAlt = false;
            KeyName = HotKeyDisplay.MouseButtonName(Model.MouseButton);
            IsUnset = Model.MouseButton is null or 0 or ushort.MaxValue;
            ShowKeyName = !IsUnset;
        }
        else
        {
            ShowCtrl = Model.IsSelectCtrl;
            ShowWin = Model.IsSelectWin;
            ShowShift = Model.IsSelectShift;
            ShowAlt = Model.IsSelectAlt;
            IsUnset = Model.SelectKey is EKey.未设置 or 0;
            KeyName = IsUnset ? string.Empty : Lang.Get(Model.SelectKey);
            ShowKeyName = !IsUnset;
        }

        if (!Model.IsEnabled || IsUnset || hotKeys is null)
        {
            IsConflict = false;
            IsAvailable = false;
        }
        else
        {
            var available = hotKeys.CheckAvailability(Model);
            IsAvailable = available;
            IsConflict = !available;
        }

        OnPropertyChanged(nameof(ShowDisabledBadge));
        OnPropertyChanged(nameof(StatusText));
    }
}
