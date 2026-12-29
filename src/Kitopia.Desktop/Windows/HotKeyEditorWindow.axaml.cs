using Kitopia.Feature.Localization;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Win32.Input;
using Kitopia.Desktop.Features.Services.HotKey;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using Ursa.Controls;

namespace Kitopia.Desktop.Windows;

public partial class HotKeyEditorWindow : UrsaWindow
{
    private readonly HotKeyModel _hotKeyModel;
    private readonly ObservableCollection<string> _processTags;
    private HotKeyType _type;
    private EKey? _selectedKey;
    private ushort? _selectedMouseButton;
    private volatile bool _isClosed;

    private readonly bool _recordOnly;
    private readonly bool _enableOnSave;
    private KeyGesture? _gesture;
    private Flyout? _saveErrorFlyout;

    public HotKeyEditorWindow(HotKeyModel hotKeyModel, string? initialValidationMessage = null, bool enableOnSave = false)
        : this(hotKeyModel, false, initialValidationMessage, enableOnSave) { }

    public HotKeyEditorWindow() : this(new HotKeyModel(), true, null, false) { }

    private HotKeyEditorWindow(HotKeyModel hotKeyModel, bool recordOnly, string? initialValidationMessage, bool enableOnSave)
    {
        ArgumentNullException.ThrowIfNull(hotKeyModel);
        InitializeComponent();
        _hotKeyModel = hotKeyModel;
        _recordOnly = recordOnly;
        _enableOnSave = enableOnSave;
        if (recordOnly)
        {
            InputTypes.IsVisible = ScopeSettings.IsVisible = false;
            Height = MinHeight = 320;
        }
        HotKeyTitle.Text = recordOnly ? Lang.Get("lang.kitopia.keyboard_hotkey") : Converter.HotKeySignNameToStringCtr.FormatFriendlyName(hotKeyModel.SignName);
        _type = hotKeyModel.Type;
        _selectedKey = hotKeyModel.SelectKey;
        AnyKey.IsChecked = _selectedKey == EKey.任意键;
        _selectedMouseButton = hotKeyModel.MouseButton;
        KeyBoard.IsChecked = !recordOnly && _type == HotKeyType.Keyboard;
        Mouse.IsChecked = _type == HotKeyType.Mouse;
        Slider.Value = hotKeyModel.PressTimeMillis;
        DragDistance.Value = hotKeyModel.DragDistancePixels;
        MouseTrigger.SelectedIndex = (int)hotKeyModel.MouseTrigger;
        HoldSettings.IsVisible = _type == HotKeyType.Mouse && MouseTrigger.SelectedIndex == 0;
        DragSettings.IsVisible = _type == HotKeyType.Mouse && MouseTrigger.SelectedIndex == 1;
        Ctrl.IsVisible = _type == HotKeyType.Keyboard && hotKeyModel.IsSelectCtrl;
        Alt.IsVisible = _type == HotKeyType.Keyboard && hotKeyModel.IsSelectAlt;
        Shift.IsVisible = _type == HotKeyType.Keyboard && hotKeyModel.IsSelectShift;
        Win.IsVisible = _type == HotKeyType.Keyboard && hotKeyModel.IsSelectWin;
        KeyName.Content = _type == HotKeyType.Keyboard ? Lang.Get(hotKeyModel.SelectKey) : HotKeyDisplay.MouseButtonName(hotKeyModel.MouseButton);
        ProcessScope.SelectedIndex = (int)hotKeyModel.ProcessScope;
        _processTags = new ObservableCollection<string>(
            hotKeyModel.ProcessNames
                .Select(HotKeyModel.NormalizeProcessName)
                .Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase));
        ProcessTagsControl.ItemsSource = _processTags;
        _processTags.CollectionChanged += (_, _) => UpdateEmptyTagsHint();
        UpdateEmptyTagsHint();

        IgnoreTextInput.IsChecked = hotKeyModel.IgnoreTextInput;
        AllowInFullScreen.IsChecked = hotKeyModel.AllowInFullScreen;
        if (!string.IsNullOrWhiteSpace(initialValidationMessage))
        {
            ValidationMessage.Text = initialValidationMessage;
        }
        UpdateCaptureHint();
        Opened += (_, _) =>
        {
            Lang.Current.PropertyChanged += OnLanguageChanged;
            MouseCaptureArea.Focus();
        };
        Closed += (_, _) =>
        {
            _isClosed = true;
            _saveErrorFlyout?.Hide();
            Lang.Current.PropertyChanged -= OnLanguageChanged;
        };
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Lang.Keys)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_isClosed) return;
            HotKeyTitle.Text = _recordOnly ? Lang.Get("lang.kitopia.keyboard_hotkey") : Converter.HotKeySignNameToStringCtr.FormatFriendlyName(_hotKeyModel.SignName);
            KeyName.Content = _type == HotKeyType.Keyboard ? Lang.Get(_selectedKey ?? EKey.未设置) : HotKeyDisplay.MouseButtonName(_selectedMouseButton);
            UpdateCaptureHint();
            ValidationMessage.Text = string.Empty;
            _saveErrorFlyout?.Hide();
        });
    }

    private void HotKeyEditorWindow_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (_type != HotKeyType.Keyboard || !MouseCaptureArea.IsKeyboardFocusWithin) return;
        var key = e.Key == Key.System ? e.PhysicalKey.ToQwertyKey() : e.Key;
        if (key is Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin
            or Key.LeftCtrl or Key.RightCtrl or Key.None) return;
        Ctrl.IsVisible = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        Alt.IsVisible = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        Shift.IsVisible = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        Win.IsVisible = e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        _selectedKey = (EKey)KeyInterop.VirtualKeyFromKey(key);
        if (_recordOnly) _gesture = new KeyGesture(key, e.KeyModifiers);
        AnyKey.IsChecked = false;
        KeyName.Content = Lang.Get(_selectedKey.Value);
        KeyName.IsVisible = true;
        e.Handled = true;
    }

    private void ButtonBase_OnClick(object sender, RoutedEventArgs e)
    {
        if ((_type == HotKeyType.Keyboard && _selectedKey is null or EKey.未设置 or 0) ||
            (_type == HotKeyType.Mouse && _selectedMouseButton is null or 0 or ushort.MaxValue))
        {
            ShowSaveError(Lang.Get("lang.kitopia.enter_a_hotkey_first"));
            return;
        }
        if (_recordOnly)
        {
            _saveErrorFlyout?.Hide();
            Close(_gesture?.ToString("g", Avalonia.Input.Platform.KeyGestureFormatInfo.Invariant));
            return;
        }
        var scope = (HotKeyProcessScope)ProcessScope.SelectedIndex;
        var processes = _processTags
            .Select(HotKeyModel.NormalizeProcessName)
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (scope != HotKeyProcessScope.All && processes.Length == 0)
        {
            ShowSaveError(Lang.Get("lang.kitopia.enter_at_least_one_process_name"));
            return;
        }
        var hotKeys = ServiceManager.RequiredServices.GetRequiredService<IHotKetImpl>();
        var candidate = new HotKeyModel(_hotKeyModel)
        {
            IsEnabled = _hotKeyModel.IsEnabled || _enableOnSave,
            IsSelectAlt = Alt.IsVisible,
            IsSelectWin = Win.IsVisible,
            IsSelectShift = Shift.IsVisible,
            IsSelectCtrl = Ctrl.IsVisible,
            SelectKey = _selectedKey ?? EKey.未设置,
            MouseButton = _selectedMouseButton,
            Type = _type,
            PressTimeMillis = (ushort)Slider.Value,
            MouseTrigger = (MouseHotKeyTrigger)MouseTrigger.SelectedIndex,
            DragDistancePixels = (ushort)(DragDistance.Value ?? 4),
            ProcessScope = scope,
            ProcessNames = processes,
            IgnoreTextInput = IgnoreTextInput.IsChecked == true,
            AllowInFullScreen = AllowInFullScreen.IsChecked == true
        };
        var result = hotKeys.ModifyWithResult(candidate);
        if (result == HotKeyEditResult.SaveFailed)
        {
            ShowSaveError(Lang.Get("lang.kitopia.messages.failed_to_save_the_configuration_recent_changes_may_not_be_written_check_the_logs"));
            return;
        }
        if (result == HotKeyEditResult.RegistrationFailed)
        {
            var isInvalidMouse = candidate.Type == HotKeyType.Mouse &&
                                 candidate.MouseTrigger == MouseHotKeyTrigger.DragRelease &&
                                 candidate.DragDistancePixels == 0;
            var status = hotKeys.GetStatus(candidate.UUID);
            var reason = HotKeyDisplay.FailureReason(status, hotKeys, Converter.HotKeySignNameToStringCtr.FormatFriendlyName);
            ShowSaveError(isInvalidMouse
                ? Lang.Get("lang.kitopia.hotkey_reason.invalid_config")
                : !string.IsNullOrEmpty(reason)
                    ? reason
                    : Lang.Get("lang.kitopia.unable_to_register_the_hotkey_it_may_be_in_use_by_another_application"));
            return;
        }
        _saveErrorFlyout?.Hide();
        Close();
    }

    private void ShowSaveError(string message)
    {
        ValidationMessage.Text = message;
        var flyout = _saveErrorFlyout ??= new Flyout
        {
            Placement = PlacementMode.TopEdgeAlignedRight
        };
        if (flyout.FlyoutPresenterTheme is null &&
            this.TryFindResource("KitopiaErrorFlyoutPresenter", out var theme) &&
            theme is ControlTheme presenterTheme)
        {
            flyout.FlyoutPresenterTheme = presenterTheme;
        }
        flyout.Content = new TextBlock
        {
            Text = message,
            MaxWidth = 280,
            FontSize = 12,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap
        };
        FlyoutBase.SetAttachedFlyout(SaveButton, flyout);
        if (IsVisible)
        {
            flyout.ShowAt(SaveButton);
        }
    }

    private void ButtonCancle_OnClick(object sender, RoutedEventArgs e) => Close();

    private void AnyKey_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (AnyKey.IsChecked != true)
        {
            if (_selectedKey == EKey.任意键)
            {
                _selectedKey = EKey.未设置;
                KeyName.Content = Lang.Get(EKey.未设置);
            }
            UpdateCaptureHint();
            return;
        }
        _selectedKey = EKey.任意键;
        Ctrl.IsVisible = Alt.IsVisible = Shift.IsVisible = Win.IsVisible = false;
        KeyName.Content = Lang.Get(EKey.任意键);
        UpdateCaptureHint();
    }

    private void InputElement_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        MouseCaptureArea.Focus();
        if (_type != HotKeyType.Mouse) return;
        var properties = e.GetCurrentPoint(this).Properties;
        _selectedMouseButton = properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed => (ushort)MouseHookType.LeftButton,
            PointerUpdateKind.RightButtonPressed => (ushort)MouseHookType.RightButton,
            PointerUpdateKind.MiddleButtonPressed => (ushort)MouseHookType.MiddleButton,
            PointerUpdateKind.XButton1Pressed => (ushort)MouseHookType.XButton1,
            PointerUpdateKind.XButton2Pressed => (ushort)MouseHookType.XButton2,
            _ => _selectedMouseButton
        };
        KeyName.Content = HotKeyDisplay.MouseButtonName(_selectedMouseButton);
        KeyName.IsVisible = true;
        e.Handled = true;
    }

    private void KeyBoard_OnClick(object? sender, RoutedEventArgs e)
    {
        _type = HotKeyType.Keyboard;
        HoldSettings.IsVisible = DragSettings.IsVisible = false;
        KeyName.Content = Lang.Get(_selectedKey ?? EKey.未设置);
        UpdateCaptureHint();
        MouseCaptureArea.Focus();
    }

    private void Mouse_OnClick(object? sender, RoutedEventArgs e)
    {
        _type = HotKeyType.Mouse;
        HoldSettings.IsVisible = MouseTrigger.SelectedIndex == 0;
        DragSettings.IsVisible = MouseTrigger.SelectedIndex == 1;
        Ctrl.IsVisible = Alt.IsVisible = Shift.IsVisible = Win.IsVisible = false;
        KeyName.Content = HotKeyDisplay.MouseButtonName(_selectedMouseButton);
        UpdateCaptureHint();
        MouseCaptureArea.Focus();
    }

    private void UpdateCaptureHint()
    {
        if (CaptureHint is null) return;
        var key = _type == HotKeyType.Mouse
            ? "lang.kitopia.hotkeys.capture_mouse_hint"
            : AnyKey?.IsChecked == true
                ? "lang.kitopia.hotkeys.capture_any_key_hint"
                : "lang.kitopia.hotkeys.capture_keyboard_hint";
        CaptureHint.Text = Lang.Get(key);
    }

    private void ProcessScope_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ProcessListSection is not null) ProcessListSection.IsVisible = ProcessScope.SelectedIndex > 0;
    }

    private void MouseTrigger_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (HoldSettings is null || DragSettings is null) return;
        HoldSettings.IsVisible = _type == HotKeyType.Mouse && MouseTrigger.SelectedIndex == 0;
        DragSettings.IsVisible = _type == HotKeyType.Mouse && MouseTrigger.SelectedIndex == 1;
    }

    private void UpdateEmptyTagsHint()
    {
        if (EmptyTagsHint is not null)
        {
            EmptyTagsHint.IsVisible = _processTags.Count == 0;
        }
    }

    private async void PickProcessButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var processName = await ServiceManager.RequiredServices.GetRequiredService<IProcessPicker>()
            .PickProcessAsync(Lang.Get("lang.kitopia.select_process"), this);
        AddProcessTag(processName);
    }

    private void AddProcessTag(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return;
        var normalized = HotKeyModel.NormalizeProcessName(rawInput);
        if (normalized.Length > 0 && !_processTags.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            _processTags.Add(normalized);
        }
        ValidationMessage.Text = string.Empty;
        _saveErrorFlyout?.Hide();
    }


    private void RemoveProcessTag_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: string tag })
        {
            _processTags.Remove(tag);
            UpdateEmptyTagsHint();
        }
    }

}
