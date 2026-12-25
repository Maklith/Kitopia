using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.Utilities;
using CommunityToolkit.Mvvm.Input;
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

    public static readonly StyledProperty<string> ScopeDescriptionProperty =
        AvaloniaProperty.Register<HotKeyShow, string>(nameof(ScopeDescription), Lang.Get("lang.kitopia.all_processes"));

    public string ScopeDescription
    {
        get => GetValue(ScopeDescriptionProperty);
        private set => SetValue(ScopeDescriptionProperty, value);
    }

    public ICommand ToggleHotKey => GetValue(ToggleHotKeyProperty);

    public static readonly StyledProperty<ICommand> InitHotKeyProperty =
        AvaloniaProperty.Register<HotKeyShow, ICommand>(nameof(InitHotKey));

    //IsActivated
    public static readonly StyledProperty<bool> IsActivatedProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(IsActivated));

    public static readonly StyledProperty<bool> IsMouseHotKeyProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(IsMouseHotKey));

    public static readonly StyledProperty<bool> HasConflictProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(HasConflict));

    public static readonly StyledProperty<bool> ShowEnableButtonProperty =
        AvaloniaProperty.Register<HotKeyShow, bool>(nameof(ShowEnableButton), true);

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

    public bool ShowEnableButton
    {
        get => GetValue(ShowEnableButtonProperty);
        private set => SetValue(ShowEnableButtonProperty, value);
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
        SetValue(RemoveHotKeyProperty, new RelayCommand(Remove));
        SetValue(EditHotKeyProperty, new RelayCommand(Edit));
        SetValue(ToggleHotKeyProperty, new RelayCommand(Toggle));
        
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

    protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        WeakEvents.ThreadSafePropertyChanged.Unsubscribe(Lang.Current, this);
        if (HotKeyModel is not null) WeakEvents.ThreadSafePropertyChanged.Unsubscribe(HotKeyModel, this);
        base.OnDetachedFromLogicalTree(e);
    }

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        WeakEvents.ThreadSafePropertyChanged.Subscribe(Lang.Current, this);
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
            hotKeyShow.ShowEnableButton = true;
            hotKeyShow.Classes.Set("conflict", false);
            hotKeyShow.ScopeDescription = Lang.Get("lang.kitopia.not_set");
            return;
        }

        var hotKeyModel = hotKeyModelN;
        var hasConflict = ServiceManager.Services?.GetService<IHotKetImpl>()?.HasConflict(hotKeyModel.UUID) == true;
        hotKeyShow.HasConflict = hasConflict;
        hotKeyShow.ShowEnableButton = !hotKeyModel.IsEnabled && !hasConflict;
        hotKeyShow.Classes.Set("conflict", hasConflict);
        hotKeyShow.ScopeDescription = HotKeyDisplay.ScopeDescription(hotKeyModel);
        if (hotKeyModel.Type == HotKeyType.Mouse)
        {
            hotKeyShow.IsActivated = hotKeyModel.IsEnabled;
            hotKeyShow.KeyType = (KeyTypeE)10000;
            hotKeyShow.KeyName = HotKeyDisplay.MouseButtonName(hotKeyModel.MouseButton);
            return;
        }

        if (hotKeyModel.IsSelectAlt) type += 10;

        if (hotKeyModel.IsSelectCtrl) type += 1000;

        if (hotKeyModel.IsSelectShift) type += 100;

        if (hotKeyModel.IsSelectWin) type += 1;

        if (type == 0000 && hotKeyModel.SelectKey != EKey.未设置) type = 10000;


        hotKeyShow.IsActivated = hotKeyModel.IsEnabled;
        hotKeyShow.KeyType = (KeyTypeE)type;
        hotKeyShow.KeyName = Lang.Get(hotKeyModel.SelectKey);
    }

    private void Remove()
    {
        if (HotKeyModel != null)
        {
            ServiceManager.Services.GetService<IHotKetImpl>()!.UnRegister(HotKeyModel.UUID);
        }
    }


    private void Edit()
    {
        if (HotKeyModel is null) return;

        if (ServiceManager.Services.GetService<IHotKetImpl>()!.GetByUuid(HotKeyModel.UUID) is null)
        {
            InitHotKey?.Execute(HotKeyModel);
        }
        ServiceManager.Services.GetRequiredService<IHotKetImpl>().RequestUserModify(HotKeyModel.UUID);
    }

    private void Toggle()
    {
        if (HotKeyModel is null) return;
        if (IsActivated)
        {
            Remove();
            return;
        }
        var hotkeys = ServiceManager.Services.GetRequiredService<IHotKetImpl>();
        if (hotkeys.GetByUuid(HotKeyModel.UUID) is null) InitHotKey?.Execute(HotKeyModel);
        var candidate = new HotKeyModel(HotKeyModel) { IsEnabled = true };
        if (!hotkeys.Modify(candidate))
        {
            ServiceManager.Services.GetService<IToastService>()!.Show(new DialogContent
            {
                Title = Lang.Format("lang.kitopia.messages.unable_to_set_hotkey_value", HotKeyModel.SignName),
                Content = Lang.Get("lang.kitopia.choose_another_hotkey_this_key_combination_is_already_in_use"),
                CloseButtonText = Lang.Get("lang.kitopia.close")
            }.ToToastRequest());
            hotkeys.RequestUserModify(HotKeyModel.UUID);
        }
    }
}
