using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Utilities;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Converter;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Services.HotKey;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace Kitopia.Desktop.Controls;

public class HotKeyShow : TemplatedControl, IWeakEventSubscriber<PropertyChangedEventArgs>
{
    public enum KeyTypeE
    {
        None = 0000,
        NoControlKey = 10000,
        CtrlAlt = 1010,
        Ctrl = 1000,
        CtrlShift = 1100,
        CtrlShiftAlt = 1110,
        Alt = 0010,
        AltShift = 0110,
        Win = 0001,
        WinShift = 0101,
        WinAlt = 0011,
        Shift = 0100
    }

    public static readonly StyledProperty<HotKeyModel?> HotKeyModelProperty =
        AvaloniaProperty.Register<HotKeyShow, HotKeyModel?>(nameof(HotKeyModel));

    public static readonly StyledProperty<KeyTypeE> KeyTypeProperty =
        AvaloniaProperty.Register<HotKeyShow, KeyTypeE>(nameof(KeyType));

    public static readonly StyledProperty<string> KeyNameProperty =
        AvaloniaProperty.Register<HotKeyShow, string>(nameof(KeyName), "-1");

    public static readonly StyledProperty<ICommand> RemoveHotKeyProperty =
        AvaloniaProperty.Register<HotKeyShow, ICommand>(nameof(RemoveHotKey));

    public static readonly StyledProperty<ICommand> EditHotKeyProperty =
        AvaloniaProperty.Register<HotKeyShow, ICommand>(nameof(EditHotKey));

    public static readonly StyledProperty<ICommand> ToggleHotKeyProperty =
        AvaloniaProperty.Register<HotKeyShow, ICommand>(nameof(ToggleHotKey));

    public static readonly StyledProperty<ICommand> RetryHotKeyProperty =
        AvaloniaProperty.Register<HotKeyShow, ICommand>(nameof(RetryHotKey));

    public static readonly StyledProperty<string> ScopeDescriptionProperty =
        AvaloniaProperty.Register<HotKeyShow, string>(nameof(ScopeDescription), Lang.Get("lang.kitopia.all_processes"));

    public string ScopeDescription
    {
        get => GetValue(ScopeDescriptionProperty);
        private set => SetValue(ScopeDescriptionProperty, value);
    }

    public ICommand ToggleHotKey => GetValue(ToggleHotKeyProperty);

    public ICommand RetryHotKey => GetValue(RetryHotKeyProperty);

    public static readonly StyledProperty<ICommand> InitHotKeyProperty =
        AvaloniaProperty.Register<HotKeyShow, ICommand>(nameof(InitHotKey));

    //IsActivated
    public static readonly StyledProperty<bool> IsActivatedProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(IsActivated));

    public static readonly StyledProperty<bool> IsMouseHotKeyProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(IsMouseHotKey));

    public static readonly StyledProperty<bool> HasConflictProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(HasConflict));

    public static readonly StyledProperty<bool> HasFailureProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(HasFailure));

    public static readonly StyledProperty<bool> NeedsAttentionProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(NeedsAttention));

    public static readonly StyledProperty<bool> IsUnsetProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(IsUnset));

    public static readonly StyledProperty<bool> ShowDisabledBadgeProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(ShowDisabledBadge), true);

    public static readonly StyledProperty<bool> ShowDisableButtonProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(ShowDisableButton));

    public static readonly StyledProperty<bool> ShowEnableButtonProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(ShowEnableButton), true);

    public static readonly StyledProperty<bool> ShowStatusBadgesProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(ShowStatusBadges), true);

    public static readonly StyledProperty<bool> IsDeferredProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(IsDeferred));

    public static readonly StyledProperty<string> StatusReasonProperty =
        AvaloniaProperty.Register<HotKeyShow, string>(nameof(StatusReason), string.Empty);

    public bool ShowStatusBadges
    {
        get => GetValue(ShowStatusBadgesProperty);
        set => SetValue(ShowStatusBadgesProperty, value);
    }

    public bool IsDeferred
    {
        get => GetValue(IsDeferredProperty);
        private set => SetValue(IsDeferredProperty, value);
    }

    public bool IsMouseHotKey
    {
        get => GetValue(IsMouseHotKeyProperty);
        private set => SetValue(IsMouseHotKeyProperty, value);
    }

    public bool HasConflict
    {
        get => GetValue(HasConflictProperty);
        private set => SetValue(HasConflictProperty, value);
    }

    public bool HasFailure
    {
        get => GetValue(HasFailureProperty);
        private set => SetValue(HasFailureProperty, value);
    }

    public bool NeedsAttention
    {
        get => GetValue(NeedsAttentionProperty);
        private set => SetValue(NeedsAttentionProperty, value);
    }

    public bool IsUnset
    {
        get => GetValue(IsUnsetProperty);
        private set => SetValue(IsUnsetProperty, value);
    }

    public bool ShowDisabledBadge
    {
        get => GetValue(ShowDisabledBadgeProperty);
        private set => SetValue(ShowDisabledBadgeProperty, value);
    }

    public bool ShowDisableButton
    {
        get => GetValue(ShowDisableButtonProperty);
        private set => SetValue(ShowDisableButtonProperty, value);
    }

    public bool ShowEnableButton
    {
        get => GetValue(ShowEnableButtonProperty);
        private set => SetValue(ShowEnableButtonProperty, value);
    }

    public string StatusReason
    {
        get => GetValue(StatusReasonProperty);
        private set => SetValue(StatusReasonProperty, value);
    }

    public bool IsActivated
    {
        get => GetValue(IsActivatedProperty);
        set => SetValue(IsActivatedProperty, value);
    }

    static HotKeyShow()
    {
        HotKeyModelProperty.Changed.AddClassHandler<HotKeyShow>((control, args) =>
        {
            control._retryFlyout?.Hide();
            if (args.OldValue is HotKeyModel oldModel)
            {
                WeakEvents.ThreadSafePropertyChanged.Unsubscribe(oldModel, control);
            }

            if (args.NewValue is HotKeyModel newModel)
            {
                WeakEvents.ThreadSafePropertyChanged.Subscribe(newModel, control);
            }
            HotKeyModelChanged(args.NewValue as HotKeyModel, control);
        });
    }

    public HotKeyShow()
    {
        SetValue(RemoveHotKeyProperty, new RelayCommand(Remove, CanManage));
        SetValue(EditHotKeyProperty, new RelayCommand(Edit, CanManage));
        SetValue(ToggleHotKeyProperty, new RelayCommand(Toggle, CanManage));
        SetValue(RetryHotKeyProperty, new RelayCommand(Retry, CanManage));

        static bool CanManage() => ServiceManager.Services?.GetService<IHotKetImpl>() is not null;
    }

    void IWeakEventSubscriber<PropertyChangedEventArgs>.OnEvent(object? sender, WeakEvent ev, PropertyChangedEventArgs e)
    {
        // A new headless application can reuse the thread but not this control's dispatcher.
        if (Dispatcher != Dispatcher.UIThread || !CheckAccess()) return;
        if (sender is Lang)
        {
            if (e.PropertyName != nameof(Lang.Keys) || !((ILogical)this).IsAttachedToLogicalTree) return;
        }
        else if (!ReferenceEquals(sender, HotKeyModel)) return;

        HotKeyModelChanged(HotKeyModel, this);
    }

    private Button? _retryButton;
    private Flyout? _retryFlyout;
    private Control? _retryFlyoutAnchor;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _retryButton = e.NameScope.Find<Button>("RetryButton");
    }

    protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        _retryFlyout?.Hide();
        WeakReferenceMessenger.Default.Unregister<HotKeyChanged>(this);
        WeakEvents.ThreadSafePropertyChanged.Unsubscribe(Lang.Current, this);
        if (HotKeyModel is not null) WeakEvents.ThreadSafePropertyChanged.Unsubscribe(HotKeyModel, this);
        base.OnDetachedFromLogicalTree(e);
    }

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        WeakEvents.ThreadSafePropertyChanged.Subscribe(Lang.Current, this);
        if (!WeakReferenceMessenger.Default.IsRegistered<HotKeyChanged>(this))
        {
            WeakReferenceMessenger.Default.Register<HotKeyChanged>(this, static (recipient, message) =>
            {
                var control = (HotKeyShow)recipient;
                if (message.Kind == HotKeyChangeKind.Removed ||
                    control.HotKeyModel?.UUID != message.Uuid)
                    return;
                if (control.Dispatcher != Dispatcher.UIThread) return;
                if (control.CheckAccess()) HotKeyModelChanged(control.HotKeyModel, control);
                else Dispatcher.UIThread.Post(() =>
                {
                    if (control.HotKeyModel?.UUID == message.Uuid)
                        HotKeyModelChanged(control.HotKeyModel, control);
                });
            });
        }
        if (HotKeyModel is null) return;
        WeakEvents.ThreadSafePropertyChanged.Unsubscribe(HotKeyModel, this);
        WeakEvents.ThreadSafePropertyChanged.Subscribe(HotKeyModel, this);
        HotKeyModelChanged(HotKeyModel, this);
    }


    [Bindable(true)]
    [Category("KeyType")]
    public HotKeyModel? HotKeyModel
    {
        get => GetValue(HotKeyModelProperty);
        set => SetValue(HotKeyModelProperty, value);
    }

    [Bindable(true)]
    [Category("KeyType")]
    public KeyTypeE KeyType
    {
        get => GetValue(KeyTypeProperty);
        private set => SetValue(KeyTypeProperty, value);
    }

    [Bindable(true)]
    [Category("KeyName")]
    public string KeyName
    {
        get => (string)GetValue(KeyNameProperty);
        private set => SetValue(KeyNameProperty, value);
    }

    [Bindable(true)]
    [Category("RemoveHotKey")]
    public ICommand RemoveHotKey
    {
        get => (ICommand)GetValue(RemoveHotKeyProperty);
        private set => SetValue(RemoveHotKeyProperty, value);
    }

    [Bindable(true)]
    [Category("EditHotKey")]
    public ICommand EditHotKey
    {
        get => (ICommand)GetValue(EditHotKeyProperty);
        private set => SetValue(EditHotKeyProperty, value);
    }

    [Bindable(true)]
    [Category("InitHotKey")]
    public ICommand InitHotKey
    {
        get => (ICommand)GetValue(InitHotKeyProperty);
        private set => SetValue(InitHotKeyProperty, value);
    }

    private static void HotKeyModelChanged(HotKeyModel? hotKeyModelN, HotKeyShow hotKeyShow)
    {
        hotKeyShow.IsMouseHotKey = hotKeyModelN?.Type == HotKeyType.Mouse;
        var type = 0000;
        if (hotKeyModelN == null)
        {
            hotKeyShow.KeyType = (KeyTypeE)type;
            hotKeyShow.IsActivated = false;
            hotKeyShow.HasConflict = false;
            hotKeyShow.HasFailure = false;
            hotKeyShow.NeedsAttention = false;
            hotKeyShow.IsUnset = false;
            hotKeyShow.IsDeferred = false;
            hotKeyShow.ShowDisabledBadge = true;
            hotKeyShow.ShowDisableButton = false;
            hotKeyShow.ShowEnableButton = true;
            hotKeyShow.StatusReason = string.Empty;
            hotKeyShow.Classes.Set("conflict", false);
            hotKeyShow.Classes.Set("failed", false);
            hotKeyShow.ScopeDescription = Lang.Get("lang.kitopia.not_set");
            return;
        }

        var hotKeyModel = hotKeyModelN;
        var hotKeys = ServiceManager.Services?.GetService<IHotKetImpl>();
        var isUnsetChord = hotKeyModel.Type == HotKeyType.Mouse
            ? hotKeyModel.MouseButton is null or 0 or ushort.MaxValue
            : hotKeyModel.SelectKey is EKey.未设置 or 0;
        var status = hotKeys?.GetByUuid(hotKeyModel.UUID) is not null
            ? hotKeys.GetStatus(hotKeyModel.UUID)
            : hotKeys is not null && hotKeyModel.IsEnabled && isUnsetChord
                ? new HotKeyStatus(HotKeyRegistrationState.Unset)
                : new HotKeyStatus(HotKeyRegistrationState.Disabled);
        var hasConflict = status.HasConflict;
        var hasFailure = status.State == HotKeyRegistrationState.Failed;
        var needsAttention = status.NeedsAttention;
        hotKeyShow.HasConflict = hasConflict;
        hotKeyShow.HasFailure = hasFailure;
        hotKeyShow.NeedsAttention = needsAttention;
        if (!needsAttention)
            hotKeyShow._retryFlyout?.Hide();
        hotKeyShow.IsUnset = hotKeyModel.IsEnabled && status.State == HotKeyRegistrationState.Unset;
        hotKeyShow.IsDeferred = hotKeyModel.IsEnabled && status.State == HotKeyRegistrationState.Deferred;
        hotKeyShow.ShowDisabledBadge = !hotKeyModel.IsEnabled || status.State == HotKeyRegistrationState.Disabled;
        hotKeyShow.ShowDisableButton = hotKeys is not null && hotKeyModel.IsEnabled;
        hotKeyShow.ShowEnableButton = hotKeys is not null && !hotKeyModel.IsEnabled;
        hotKeyShow.StatusReason = hotKeys is null
            ? Lang.Get("lang.kitopia.this_feature_is_unavailable_on_this_platform")
            : HotKeyDisplay.FailureReason(status, hotKeys, HotKeySignNameToStringCtr.FormatFriendlyName);
        hotKeyShow.Classes.Set("conflict", hasConflict);
        hotKeyShow.Classes.Set("failed", hasFailure);
        hotKeyShow.ScopeDescription = HotKeyDisplay.ScopeDescription(hotKeyModel);
        if (hotKeyModel.Type == HotKeyType.Mouse)
        {
            hotKeyShow.IsActivated = status.IsActive;
            hotKeyShow.KeyType = (KeyTypeE)10000;
            hotKeyShow.KeyName = HotKeyDisplay.MouseButtonName(hotKeyModel.MouseButton);
            return;
        }

        if (hotKeyModel.IsSelectAlt) type += 10;

        if (hotKeyModel.IsSelectCtrl) type += 1000;

        if (hotKeyModel.IsSelectShift) type += 100;

        if (hotKeyModel.IsSelectWin) type += 1;

        if (type == 0000 && hotKeyModel.SelectKey != EKey.未设置) type = 10000;


        hotKeyShow.IsActivated = status.IsActive;
        hotKeyShow.KeyType = (KeyTypeE)type;
        hotKeyShow.KeyName = Lang.Get(hotKeyModel.SelectKey);
    }

    private void Remove()
    {
        if (HotKeyModel is not null && ServiceManager.Services?.GetService<IHotKetImpl>() is { } hotkeys &&
            hotkeys.UnRegisterWithResult(HotKeyModel.UUID) == HotKeyEditResult.SaveFailed)
            ShowRetryFlyout(Lang.Get("lang.kitopia.messages.failed_to_save_the_configuration_recent_changes_may_not_be_written_check_the_logs"));
    }

    private void Retry()
    {
        if (HotKeyModel is null || ServiceManager.Services?.GetService<IHotKetImpl>() is not { } hotkeys) return;
        var succeeded = hotkeys.Retry(HotKeyModel.UUID);
        HotKeyModelChanged(HotKeyModel, this);
        if (!succeeded && NeedsAttention)
        {
            var reason = HotKeyDisplay.FailureReason(hotkeys.GetStatus(HotKeyModel.UUID), hotkeys, HotKeySignNameToStringCtr.FormatFriendlyName);
            var message = string.IsNullOrEmpty(reason)
                ? Lang.Get("lang.kitopia.choose_another_hotkey_this_key_combination_is_already_in_use")
                : Lang.Format("lang.kitopia.hotkey_reason.retry_failed", reason);
            ShowRetryFlyout(message);
        }
        else
        {
            _retryFlyout?.Hide();
        }
    }

    private void ShowRetryFlyout(string message)
    {
        Control anchor = _retryButton is { IsVisible: true } button ? button : this;
        var flyout = _retryFlyout ??= new Flyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight
        };
        if (flyout.FlyoutPresenterTheme is null &&
            this.TryFindResource("KitopiaErrorFlyoutPresenter", out var theme) &&
            theme is ControlTheme presenterTheme)
        {
            flyout.FlyoutPresenterTheme = presenterTheme;
        }
        if (_retryFlyoutAnchor is not null && !ReferenceEquals(_retryFlyoutAnchor, anchor))
        {
            flyout.Hide();
            FlyoutBase.SetAttachedFlyout(_retryFlyoutAnchor, null);
        }
        _retryFlyoutAnchor = anchor;
        flyout.Content = new TextBlock
        {
            Text = message,
            MaxWidth = 260,
            FontSize = 12,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap
        };
        FlyoutBase.SetAttachedFlyout(anchor, flyout);
        flyout.ShowAt(anchor);
    }

    private void Edit()
    {
        if (HotKeyModel is null || ServiceManager.Services?.GetService<IHotKetImpl>() is not { } hotkeys) return;
        if (hotkeys.GetByUuid(HotKeyModel.UUID) is null) InitHotKey?.Execute(HotKeyModel);
        hotkeys.RequestUserModify(HotKeyModel.UUID);
    }

    private void Toggle()
    {
        if (HotKeyModel is null) return;
        if (HotKeyModel.IsEnabled)
        {
            Remove();
            return;
        }
        if (ServiceManager.Services?.GetService<IHotKetImpl>() is not { } hotkeys) return;
        if (hotkeys.GetByUuid(HotKeyModel.UUID) is null) InitHotKey?.Execute(HotKeyModel);
        var candidate = new HotKeyModel(HotKeyModel) { IsEnabled = true };
        var result = hotkeys.ModifyWithResult(candidate);
        if (result == HotKeyEditResult.SaveFailed)
        {
            ShowRetryFlyout(Lang.Get("lang.kitopia.messages.failed_to_save_the_configuration_recent_changes_may_not_be_written_check_the_logs"));
            return;
        }
        if (result == HotKeyEditResult.RegistrationFailed)
        {
            var isUnset = candidate.Type == HotKeyType.Mouse
                ? candidate.MouseButton is null or 0 or ushort.MaxValue
                : candidate.SelectKey is EKey.未设置 or 0;
            var isInvalidMouse = candidate.Type == HotKeyType.Mouse &&
                                 candidate.MouseTrigger == MouseHotKeyTrigger.DragRelease &&
                                 candidate.DragDistancePixels == 0;
            var reason = HotKeyDisplay.FailureReason(hotkeys.GetStatus(HotKeyModel.UUID), hotkeys, HotKeySignNameToStringCtr.FormatFriendlyName);
            var content = isUnset
                ? Lang.Get("lang.kitopia.enter_a_hotkey_first")
                : isInvalidMouse
                    ? Lang.Get("lang.kitopia.hotkey_reason.invalid_config")
                    : !string.IsNullOrEmpty(reason)
                        ? reason
                        : Lang.Get("lang.kitopia.choose_another_hotkey_this_key_combination_is_already_in_use");
            hotkeys.RequestUserModify(HotKeyModel.UUID, content, enableOnSave: true);
        }
    }
}
