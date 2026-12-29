using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.HotKey;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using Serilog;
using SharpHook;
using SharpHook.Data;
using Vanara.PInvoke;

namespace Kitopia.Desktop.Platform.Windows;

public class HotKeyImpl : IHotKetImpl
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<HotKeyImpl>();
    private static Avalonia.Controls.Window _globalHotKeyWindow = null!;
    private static readonly ConcurrentDictionary<string, HotkeyInfo> HotKeys = new();
    private SimpleGlobalHook? _inputHook;
    private bool _wndProcHookAttached;
    private static readonly HashSet<ushort> PressedKeys = new();

    public class HotkeyInfo
    {
        public required HotKeyModel HotKeyModel;
        // Legacy callers may edit the registered instance before calling Modify.
        internal HotKeyModel AppliedSettings = null!;
        // 正数为 Win32 热键 ID，0 为共享钩子处理的快捷键，-1 为停用或延迟注册。
        public int Id;
        public bool IsDeferred;
        public HotKeyStatus Status = new(HotKeyRegistrationState.Disabled);
        public required Action<HotKeyModel> CallBack;
        public DispatcherTimer? Timer;
        public HWND PressWindow;
        public PixelPoint? PressPosition;
    }

    private static int _id;

    public void Init()
    {
        Dispatcher.UIThread.Invoke(() =>
        {
            // Win32 creates the handle during construction. Showing the window would take focus at startup.
            _globalHotKeyWindow = new Window { ShowInTaskbar = false };
        });
    }

    public void StartHook()
    {
        if (!_wndProcHookAttached)
        {
            Win32Properties.AddWndProcHookCallback(_globalHotKeyWindow, OnWndProc);
            _wndProcHookAttached = true;
        }

        if (!ConfigManger.Config.mouseCapture)
        {
            foreach (var (_, hotkey) in HotKeys)
            {
                hotkey.Timer?.Stop();
                hotkey.PressPosition = null;
            }
        }

        // SharpHook 在同一进程中只能运行一个监听器。
        if (_inputHook is not null) return;
        _inputHook = ServiceManager.RequiredServices.GetRequiredService<SimpleGlobalHook>();
        _inputHook.MousePressed += OnMousePressed;
        _inputHook.MouseReleased += OnMouseReleased;
        _inputHook.KeyPressed += OnKeyPressed;
        _inputHook.KeyReleased += OnKeyReleased;
        _ = _inputHook.RunAsync().ContinueWith(task =>
            LogManager.Logger.Error(task.Exception, "快捷键监听启动失败"),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    private static void OnKeyPressed(object? sender, KeyboardHookEventArgs e)
    {
        var key = e.Data.RawCode;
        if (PressedKeys.Contains(key))
        {
            e.SuppressEvent = true;
            return;
        }

        var mask = e.RawEvent.Mask;
        foreach (var (_, hotkey) in HotKeys)
        {
            var model = hotkey.HotKeyModel;
            var anyKey = model.SelectKey == EKey.任意键;
            if (hotkey.Id != 0 || !model.IsEnabled || model.Type != HotKeyType.Keyboard ||
                (!anyKey && (int)model.SelectKey != key) ||
                model.IsSelectCtrl != ((mask & EventMask.Ctrl) != 0) ||
                model.IsSelectAlt != ((mask & EventMask.Alt) != 0) ||
                (!anyKey && model.IsSelectShift != ((mask & EventMask.Shift) != 0)) ||
                model.IsSelectWin != ((mask & EventMask.Meta) != 0)) continue;
            var foreground = User32.GetForegroundWindow();
            if (!CanExecuteInWindow(model, foreground)) continue;
            var text = anyKey ? GetCharacter(key, mask, foreground) : null;
            if (anyKey && string.IsNullOrEmpty(text)) continue;
            PressedKeys.Add(key);
            e.SuppressEvent = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (hotkey.Id == 0 && model.IsEnabled && User32.GetForegroundWindow() == foreground &&
                    CanExecuteInWindow(model, foreground))
                {
                    model.TriggerText = text;
                    InvokeHotkey(hotkey);
                }
            });
            return;
        }
    }

    private static void OnKeyReleased(object? sender, KeyboardHookEventArgs e)
    {
        if (PressedKeys.Remove(e.Data.RawCode)) e.SuppressEvent = true;
    }

    internal static string? GetCharacter(ushort key, EventMask mask, HWND window)
    {
        // SimulateTextEntry sends Unicode packets, not virtual keys to translate again.
        if (key == (ushort)User32.VK.VK_PACKET) return null;
        if ((mask & (EventMask.Ctrl | EventMask.Alt | EventMask.Meta)) != 0) return null;
        var state = new byte[256];
        if ((mask & EventMask.Shift) != 0) state[0x10] = 0x80;
        if ((mask & EventMask.CapsLock) != 0) state[0x14] = 1;
        if ((mask & EventMask.NumLock) != 0) state[0x90] = 1;
        var thread = User32.GetWindowThreadProcessId(window, out _);
        var layout = User32.GetKeyboardLayout(thread);
        var scanCode = User32.MapVirtualKeyEx(key, User32.MAPVK.MAPVK_VK_TO_VSC, layout);
        var text = new StringBuilder(8);
        // Flag 4 preserves the layout's dead-key buffer while probing the character.
        var length = User32.ToUnicodeEx(key, scanCode, state, text, text.Capacity, 4, layout);
        return length > 0 && !char.IsControl(text[0]) ? text.ToString(0, length) : null;
    }

    internal static bool CanExecuteInWindow(HotKeyModel model, HWND window)
    {
        var config = ConfigManger.Config;
        ApplyQuickMenuScope(model, config);
        if (model.UUID == config?.quickMenuHotKey.UUID &&
            ServiceManager.Services?.GetService<IQuickMenuService>()?.OwnsWindow((nint)window) == true)
            return true; // This invocation only closes the open palette; scope applies when opening it.
        if (model.UUID == config?.explorerSearchHotKey.UUID &&
            !ExplorerFileSelection.IsFileListFocused(window)) return false;
        if (!model.AllowInFullScreen && WindowFullScreenDetector.IsFullScreenWindow(window)) return false;
        if (model.ProcessScope != HotKeyProcessScope.All &&
            !model.CanExecuteInProcess(WindowToolServiceWindow.GetProcessName(window))) return false;
        if (model.IgnoreTextInput)
        {
            var info = new User32.GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<User32.GUITHREADINFO>() };
            if (!User32.GetGUIThreadInfo(0, ref info)) return false;
            var name = new StringBuilder(128);
            User32.GetClassName(info.hwndFocus, name, name.Capacity);
            if (name.ToString().Contains("Edit", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static void OnMousePressed(object? sender, MouseHookEventArgs e)
    {
        var dataButton = (ushort)e.Data.Button;
        if (dataButton == 0) return;
        var foreground = User32.GetForegroundWindow();
        var position = new PixelPoint(e.Data.X, e.Data.Y);

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (!ConfigManger.Config.mouseCapture || User32.GetForegroundWindow() != foreground) return;
                foreach (var (_, value) in HotKeys)
                {
                    if (value.HotKeyModel.Type != HotKeyType.Mouse || value.Id == -1 ||
                        !value.HotKeyModel.IsEnabled || value.HotKeyModel.MouseButton != dataButton) continue;

                    if (!CanExecuteInWindow(value.HotKeyModel, foreground)) continue;
                    value.PressWindow = foreground;
                    value.PressPosition = position;
                    value.HotKeyModel.TriggerPosition = null;
                    if (value.HotKeyModel.MouseTrigger == MouseHotKeyTrigger.DragRelease) continue;

                    if (value.Timer is null)
                    {
                        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(value.HotKeyModel.PressTimeMillis) };
                        timer.Tick += (_, _) =>
                        {
                            timer.Stop();
                            try
                            {
                                if (value.Id != -1 && value.HotKeyModel.IsEnabled && ConfigManger.Config.mouseCapture &&
                                    User32.GetForegroundWindow() == value.PressWindow &&
                                    CanExecuteInWindow(value.HotKeyModel, value.PressWindow))
                                    InvokeHotkey(value);
                            }
                            catch (Exception exception)
                            {
                                LogManager.Logger.Warning(exception, "执行鼠标快捷键失败");
                            }
                        };
                        value.Timer = timer;
                    }

                    value.Timer.Start();
                }
            }
            catch (Exception exception)
            {
                LogManager.Logger.Warning(exception, "处理鼠标快捷键按下事件失败");
            }
        });
    }

    private static void OnMouseReleased(object? sender, MouseHookEventArgs e)
    {
        var dataButton = (ushort)e.Data.Button;
        if (dataButton == 0) return;
        var foreground = User32.GetForegroundWindow();
        var position = new PixelPoint(e.Data.X, e.Data.Y);

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                foreach (var (_, value) in HotKeys)
                {
                    var model = value.HotKeyModel;
                    if (model.Type != HotKeyType.Mouse || model.MouseButton != dataButton) continue;
                    value.Timer?.Stop();
                    var pressPosition = value.PressPosition;
                    value.PressPosition = null;
                    if (model.MouseTrigger != MouseHotKeyTrigger.DragRelease || pressPosition is not { } start ||
                        value.Id != 0 || !model.IsEnabled || !ConfigManger.Config.mouseCapture ||
                        (nint)foreground == 0 || foreground != value.PressWindow ||
                        User32.GetForegroundWindow() != foreground || !CanExecuteInWindow(model, foreground)) continue;

                    var deltaX = (long)position.X - start.X;
                    var deltaY = (long)position.Y - start.Y;
                    if (deltaX * deltaX + deltaY * deltaY < (long)model.DragDistancePixels * model.DragDistancePixels)
                        continue;

                    model.TriggerPosition = position;
                    InvokeHotkey(value);
                }
            }
            catch (Exception exception)
            {
                LogManager.Logger.Warning(exception, "处理鼠标快捷键释放事件失败");
            }
        });
    }

    private static IntPtr OnWndProc(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam, ref bool handled)
    {
        if (msg == (uint)User32.WindowMessage.WM_HOTKEY)
        {
            var int32 = wparam.ToInt32();
            var hotkey = HotKeys.FirstOrDefault(entry => entry.Value.Id == int32 && entry.Value.Status.IsActive &&
                entry.Value.HotKeyModel.IsEnabled).Value;
            if (hotkey is not null && CanExecuteInWindow(hotkey.HotKeyModel, User32.GetForegroundWindow()))
                InvokeHotkey(hotkey);
        }

        return IntPtr.Zero;
    }

    private static void InvokeHotkey(HotkeyInfo hotkey)
    {
        var model = hotkey.HotKeyModel;
        Logger.Information("快捷键触发：{HotKeyName}，UUID：{HotKeyUuid}，输入类型：{HotKeyType}，触发方式：{Trigger}",
            model.SignName, model.UUID, model.Type,
            model.Type == HotKeyType.Mouse ? model.MouseTrigger.ToString() : "KeyPress");
        hotkey.CallBack(model);
    }

    
    private static void NotifyChanged(string uuid, HotKeyChangeKind kind)
    {
        try { WeakReferenceMessenger.Default.Send(new HotKeyChanged(uuid, kind)); }
        catch (Exception error) { Logger.Error(error, "快捷键 {Uuid} 变更通知 {Kind} 失败", uuid, kind); }
    }

    public bool Register(HotKeyModel model, Action<HotKeyModel> callback, bool initHotKey = true)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.Invoke(() => Register(model, callback, initHotKey));

        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(callback);
        if (HotKeys.TryGetValue(model.UUID, out var existing))
        {
            var wasDeferred = existing.IsDeferred;
            existing.IsDeferred = false;
            var result = ModifyWithResult(model);
            if (result != HotKeyEditResult.Success)
            {
                existing.IsDeferred = wasDeferred && existing.Id < 0 &&
                                      (ConfigManger.IsFirstRunSetupPending || result == HotKeyEditResult.SaveFailed);
                return false;
            }
            existing.CallBack = callback;
            return true;
        }

        if (!initHotKey) model.IsEnabled = false;
        var registered = TryRegister(model, out var id, out var status);
        HotKeys[model.UUID] = new HotkeyInfo
        {
            HotKeyModel = model,
            AppliedSettings = new HotKeyModel(model),
            Id = id,
            Status = status,
            CallBack = callback
        };
        NotifyChanged(model.UUID, HotKeyChangeKind.Added);
        return registered;
    }

    public bool RegisterDeferred(HotKeyModel model, Action<HotKeyModel> callback)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.Invoke(() => RegisterDeferred(model, callback));

        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(callback);
        if (HotKeys.TryGetValue(model.UUID, out var existing))
        {
            existing.CallBack = callback;
            return true;
        }

        HotKeys[model.UUID] = new HotkeyInfo
        {
            HotKeyModel = model,
            AppliedSettings = new HotKeyModel(model),
            Id = -1,
            IsDeferred = true,
            Status = GetInactiveStatus(model, deferred: true),
            CallBack = callback
        };
        NotifyChanged(model.UUID, HotKeyChangeKind.Added);
        return true;
    }

    public bool CheckAvailability(HotKeyModel model)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.Invoke(() => CheckAvailability(model));

        ArgumentNullException.ThrowIfNull(model);
        if (!model.IsEnabled) return true;
        if (model.Type == HotKeyType.Mouse)
            return IsValidMouseHotKey(model);
        if (model.SelectKey is EKey.未设置 or 0) return false;
        if (FindHotKeyConflict(model, includeDeferred: true) is not null) return false;
        if (IsHookKeyboardHotKey(model) || model.UUID == ConfigManger.Config?.quickMenuHotKey.UUID) return true;

        // An active Win32 hotkey with the same chord belongs to this UUID and would collide with its own probe.
        if (HotKeys.TryGetValue(model.UUID, out var current) && current.Id > 0 &&
            SameKeyboardChord(current.HotKeyModel, model))
            return true;

        if (_globalHotKeyWindow?.TryGetPlatformHandle() is not { } handle) return false;
        var modifiers = ToWin32Modifiers(model);
        var probeId = ++_id;
        if (!User32.RegisterHotKey(handle.Handle, probeId, modifiers, (uint)model.SelectKey))
            return false;
        User32.UnregisterHotKey(handle.Handle, probeId);
        return true;
    }

    public bool HasConflict(string uuid) => GetStatus(uuid).HasConflict;

    public HotKeyStatus GetStatus(string uuid) =>
        !string.IsNullOrEmpty(uuid) && HotKeys.TryGetValue(uuid, out var hotkey)
            ? hotkey.Status
            : new HotKeyStatus(HotKeyRegistrationState.Disabled);

    public IReadOnlyList<HotKeyModel> GetAttentionHotKeys() =>
        HotKeys.Values
            .Where(hotkey => hotkey.Status.NeedsAttention)
            .Select(hotkey => hotkey.HotKeyModel)
            .ToArray();

    public bool Retry(string uuid)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.Invoke(() => Retry(uuid));
        if (string.IsNullOrEmpty(uuid) || !HotKeys.TryGetValue(uuid, out var hotkey))
            return false;
        if (hotkey.IsDeferred || ConfigManger.IsFirstRunSetupPending)
            return false;
        // A native rollback may have failed. Do not drop that ID or reactivate it on retry.
        if (hotkey.Id > 0 && !hotkey.Status.IsActive && !StopRegistration(hotkey)) return false;
        if (!hotkey.HotKeyModel.IsEnabled)
        {
            if (hotkey.Status.State != HotKeyRegistrationState.Disabled)
            {
                hotkey.Status = new HotKeyStatus(HotKeyRegistrationState.Disabled);
                NotifyChanged(uuid, HotKeyChangeKind.StatusChanged);
            }
            return false;
        }
        if (hotkey.Id >= 0 && hotkey.Status.IsActive)
            return true;

        var previous = hotkey.Status;
        var registered = TryRegister(hotkey.HotKeyModel, out var id, out var status);
        hotkey.Id = registered ? id : -1;
        hotkey.Status = status;
        if (previous != status)
            NotifyChanged(uuid, HotKeyChangeKind.StatusChanged);
        return registered;
    }

    public IReadOnlyList<HotKeyModel> ActivateDeferred()
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.Invoke(ActivateDeferred);

        var conflicts = new List<HotKeyModel>();
        foreach (var (uuid, hotkey) in HotKeys.ToArray())
        {
            if (!hotkey.IsDeferred) continue;
            hotkey.IsDeferred = false;
            if (!hotkey.HotKeyModel.IsEnabled)
            {
                hotkey.Status = new HotKeyStatus(HotKeyRegistrationState.Disabled);
                NotifyChanged(uuid, HotKeyChangeKind.StatusChanged);
                continue;
            }
            if (TryRegister(hotkey.HotKeyModel, out var id, out var status))
            {
                hotkey.Id = id;
                hotkey.Status = status;
                NotifyChanged(uuid, HotKeyChangeKind.StatusChanged);
                continue;
            }

            hotkey.Id = -1;
            hotkey.Status = status;
            NotifyChanged(uuid, HotKeyChangeKind.StatusChanged);
            if (status.NeedsAttention)
                conflicts.Add(hotkey.HotKeyModel);
        }

        return conflicts;
    }

    private static bool IsUnsetHotKey(HotKeyModel model) =>
        model.Type == HotKeyType.Mouse
            ? model.MouseButton is null or 0 or ushort.MaxValue
            : model.SelectKey is EKey.未设置 or 0;

    private static HotKeyStatus GetInactiveStatus(HotKeyModel model, bool deferred) =>
        !model.IsEnabled
            ? new HotKeyStatus(HotKeyRegistrationState.Disabled)
            : IsUnsetHotKey(model)
                ? new HotKeyStatus(HotKeyRegistrationState.Unset)
                : new HotKeyStatus(deferred ? HotKeyRegistrationState.Deferred : HotKeyRegistrationState.Disabled);

    private static bool IsValidMouseHotKey(HotKeyModel model) =>
        model.MouseButton is not (null or 0 or ushort.MaxValue) &&
        (model.MouseTrigger != MouseHotKeyTrigger.DragRelease || model.DragDistancePixels != 0);

    private static bool IsHookKeyboardHotKey(HotKeyModel model) =>
        model.SelectKey == EKey.任意键 || model.ProcessScope != HotKeyProcessScope.All || model.IgnoreTextInput ||
        !model.AllowInFullScreen || model.UUID == ConfigManger.Config?.explorerSearchHotKey.UUID;

    private static bool SameKeyboardChord(HotKeyModel left, HotKeyModel right) =>
        left.SelectKey == right.SelectKey && left.IsSelectCtrl == right.IsSelectCtrl &&
        left.IsSelectAlt == right.IsSelectAlt && left.IsSelectShift == right.IsSelectShift &&
        left.IsSelectWin == right.IsSelectWin;

    private static string? FindHotKeyConflict(HotKeyModel model, bool includeDeferred)
    {
        var quickMenuId = ConfigManger.Config?.quickMenuHotKey.UUID;
        foreach (var entry in HotKeys)
        {
            if (entry.Value is not { HotKeyModel: { IsEnabled: true, Type: HotKeyType.Keyboard } registered } info)
                continue;
            if (info.Id == -1 && !(includeDeferred && info.IsDeferred))
                continue;
            if (model.UUID == registered.UUID || !SameKeyboardChord(model, registered))
                continue;
            if ((quickMenuId is not null && (model.UUID == quickMenuId || registered.UUID == quickMenuId)) ||
                (model.SelectKey != EKey.任意键 &&
                 model.ProcessScope == HotKeyProcessScope.All &&
                 registered.ProcessScope == HotKeyProcessScope.All))
                return registered.UUID;
        }

        return null;
    }

    private static User32.HotKeyModifiers ToWin32Modifiers(HotKeyModel model)
    {
        User32.HotKeyModifiers modifiers = 0;
        if (model.IsSelectAlt) modifiers |= User32.HotKeyModifiers.MOD_ALT;
        if (model.IsSelectCtrl) modifiers |= User32.HotKeyModifiers.MOD_CONTROL;
        if (model.IsSelectShift) modifiers |= User32.HotKeyModifiers.MOD_SHIFT;
        if (model.IsSelectWin) modifiers |= User32.HotKeyModifiers.MOD_WIN;
        return modifiers;
    }

    private static void ApplyQuickMenuScope(HotKeyModel model, KitopiaConfig? config = null)
    {
        config ??= ConfigManger.Config;
        if (config is null || model.UUID != config.quickMenuHotKey.UUID) return;
        model.ProcessScope = HotKeyProcessScope.Include;
        model.ProcessNames = config.quickMenuLayout.GetConfiguredProcesses();
    }

    private static bool TryRegister(HotKeyModel model, out int id, out HotKeyStatus status)
    {
        ApplyQuickMenuScope(model);
        id = -1;
        if (!model.IsEnabled)
        {
            status = new HotKeyStatus(HotKeyRegistrationState.Disabled);
            return true;
        }
        if (model.Type == HotKeyType.Mouse)
        {
            if (IsUnsetHotKey(model))
            {
                status = new HotKeyStatus(HotKeyRegistrationState.Unset);
                return false;
            }
            if (!IsValidMouseHotKey(model))
            {
                status = new HotKeyStatus(HotKeyRegistrationState.Failed, HotKeyFailureReason.InvalidConfig);
                return false;
            }
            id = 0;
            status = new HotKeyStatus(HotKeyRegistrationState.Active);
            return true;
        }
        if (IsUnsetHotKey(model))
        {
            status = new HotKeyStatus(HotKeyRegistrationState.Unset);
            return false;
        }
        if (FindHotKeyConflict(model, includeDeferred: false) is { } conflictingUuid)
        {
            status = new HotKeyStatus(HotKeyRegistrationState.Conflict, HotKeyFailureReason.DuplicateInApp, conflictingUuid);
            return false;
        }
        if (IsHookKeyboardHotKey(model))
        {
            id = 0;
            status = new HotKeyStatus(HotKeyRegistrationState.Active);
            return true;
        }

        var modifiers = ToWin32Modifiers(model);
        var nextId = ++_id;
        if (_globalHotKeyWindow?.TryGetPlatformHandle() is not { } handle)
        {
            status = new HotKeyStatus(HotKeyRegistrationState.Failed, HotKeyFailureReason.PlatformUnavailable);
            return false;
        }
        if (!User32.RegisterHotKey(handle.Handle, nextId, modifiers, (uint)model.SelectKey))
        {
            status = new HotKeyStatus(HotKeyRegistrationState.Conflict, HotKeyFailureReason.OccupiedBySystem);
            return false;
        }
        id = nextId;
        status = new HotKeyStatus(HotKeyRegistrationState.Active);
        return true;
    }

    private static bool StopRegistration(HotkeyInfo hotkey)
    {
        if (hotkey.Id > 0 && !User32.UnregisterHotKey(
                _globalHotKeyWindow.TryGetPlatformHandle()!.Handle, hotkey.Id)) return false;
        hotkey.Id = -1;
        hotkey.Timer?.Stop();
        hotkey.Timer = null;
        hotkey.PressPosition = null;
        hotkey.HotKeyModel.TriggerPosition = null;
        return true;
    }

    public bool UnRegister(HotKeyModel model) => UnRegister(model.UUID);

    public bool UnRegister(string uuid) => UnRegisterWithResult(uuid) == HotKeyEditResult.Success;

    public HotKeyEditResult UnRegisterWithResult(string uuid)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.Invoke(() => UnRegisterWithResult(uuid));
        return HotKeys.TryGetValue(uuid, out var hotkey)
            ? ModifyWithResult(new HotKeyModel(hotkey.HotKeyModel) { IsEnabled = false })
            : HotKeyEditResult.RegistrationFailed;
    }

    public bool Remove(string uuid)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.Invoke(() => Remove(uuid));
        if (string.IsNullOrEmpty(uuid) || !HotKeys.TryGetValue(uuid, out var hotkey) ||
            !StopRegistration(hotkey)) return false;
        // Removing a registration (e.g. unloading a plugin) must retain its configured enabled intent.
        HotKeys.TryRemove(uuid, out _);
        NotifyChanged(uuid, HotKeyChangeKind.Removed);
        return true;
    }

    public bool RequestUserModify(string uuid) => RequestUserModify(uuid, null, false);

    public bool RequestUserModify(string uuid, string? initialValidationMessage, bool enableOnSave = false)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.Invoke(() => RequestUserModify(uuid, initialValidationMessage, enableOnSave));
        if (!HotKeys.ContainsKey(uuid)) return false;
        ServiceManager.Services?.GetService<IHotKeyEditor>()?.EditByUuid(uuid, null, initialValidationMessage, enableOnSave);
        return true;
    }

    public bool Modify(HotKeyModel candidate) => ModifyWithResult(candidate) == HotKeyEditResult.Success;

    public HotKeyEditResult ModifyWithResult(HotKeyModel candidate)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.Invoke(() => ModifyWithResult(candidate));
        if (!HotKeys.TryGetValue(candidate.UUID, out var hotkey)) return HotKeyEditResult.RegistrationFailed;

        var model = hotkey.HotKeyModel;
        var previousId = hotkey.Id;
        var previousStatus = hotkey.Status;
        var wasDeferred = hotkey.IsDeferred;
        var defer = wasDeferred || ConfigManger.IsFirstRunSetupPending;
        if ((defer && candidate.IsEnabled && !CheckAvailability(candidate)) || !StopRegistration(hotkey))
        {
            if (ReferenceEquals(candidate, model)) model.ApplySettings(hotkey.AppliedSettings);
            return HotKeyEditResult.RegistrationFailed;
        }

        var id = -1;
        var status = GetInactiveStatus(candidate, defer);
        var registered = defer || TryRegister(candidate, out id, out status);
        if (registered)
        {
            hotkey.Id = id;
            hotkey.IsDeferred = defer;
            hotkey.Status = status;
            if (ConfigManger.TrySaveHotKey(model, candidate))
            {
                hotkey.AppliedSettings = new HotKeyModel(model);
                NotifyChanged(candidate.UUID, HotKeyChangeKind.Updated);
                return HotKeyEditResult.Success;
            }

            if (!StopRegistration(hotkey))
            {
                // Keep the native ID for cleanup, but suppress dispatch of the rejected chord.
                Logger.Error("无法撤销未保存的快捷键注册 {Uuid}，ID：{Id}", candidate.UUID, id);
                if (ReferenceEquals(candidate, model)) model.ApplySettings(hotkey.AppliedSettings);
                hotkey.Status = new HotKeyStatus(HotKeyRegistrationState.Failed, HotKeyFailureReason.PlatformUnavailable);
                NotifyChanged(candidate.UUID, HotKeyChangeKind.StatusChanged);
                return HotKeyEditResult.SaveFailed;
            }
        }

        if (ReferenceEquals(candidate, model)) model.ApplySettings(hotkey.AppliedSettings);
        hotkey.IsDeferred = wasDeferred;
        if (registered && previousId <= 0)
        {
            // A rejected write must not activate a deferred, disabled or previously failed shortcut.
            hotkey.Id = previousId;
            hotkey.Status = previousStatus;
        }
        else
        {
            TryRegister(model, out hotkey.Id, out hotkey.Status);
            if (previousStatus != hotkey.Status)
                NotifyChanged(candidate.UUID, HotKeyChangeKind.StatusChanged);
        }
        return registered ? HotKeyEditResult.SaveFailed : HotKeyEditResult.RegistrationFailed;
    }

    public HotKeyModel? GetByUuid(string uuid)
    {
        if (HotKeys.ContainsKey(uuid)) return HotKeys[uuid].HotKeyModel;

        return null;
    }

    public bool IsActive(string uuid)
    {
        if (HotKeys.TryGetValue(uuid, out var hotkeyInfo))
            return !hotkeyInfo.IsDeferred && hotkeyInfo.Id >= 0 && hotkeyInfo.Status.IsActive && hotkeyInfo.HotKeyModel.IsEnabled;

        return false;
    }

    public IEnumerable<HotKeyModel> GetAllRegistered()
    {
        return HotKeys.Select(entry => entry.Value.HotKeyModel);
    }
}
