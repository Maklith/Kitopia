#if WINDOWS
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using Kitopia.Desktop.Features.QuickMenu;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Desktop.ViewModels;
using Kitopia.Desktop.Windows;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;
using SharpHook;
using Vanara.PInvoke;

namespace Kitopia.Desktop.Services;

public sealed class QuickMenuService(IConfigService configService, IWindowTool windowTool, INotificationService notifications,
    SimpleGlobalHook inputHook, IHotKetImpl hotkeys, IActionRegistry actionRegistry,
    ExplorerFileSelection? explorerFileSelection = null) : IQuickMenuService
{
    private QuickMenuWindow? _window;
    private QuickMenuEditorWindow? _editor;
    private nint _menuHandle;

    public bool OwnsWindow(nint handle) => handle != 0 && Volatile.Read(ref _menuHandle) == handle;

    public void Toggle(HotKeyModel? trigger = null)
    {
        var position = trigger?.TriggerPosition;
        if (position is null && User32.GetCursorPos(out var cursor))
            position = new PixelPoint(cursor.X, cursor.Y);
        var source = User32.GetForegroundWindow();
        if (Dispatcher.UIThread.CheckAccess()) ToggleAt(position, source);
        else Dispatcher.UIThread.Post(() => ToggleAt(position, source));
    }

    private void ToggleAt(PixelPoint? position, HWND source)
    {
        if (_window is { } open)
        {
            open.Close();
            return;
        }
        if (position is not { } anchor) return;

        var process = WindowToolServiceWindow.GetProcessName(source);
        if (string.IsNullOrWhiteSpace(process)) return;
        var layout = configService.Config.quickMenuLayout;
        var actions = layout.GetApplicationActions(process);
        if (actions.Count == 0) return;

        IReadOnlyList<string> selectedFiles = [];
        if (string.Equals(HotKeyModel.NormalizeProcessName(process), "explorer", StringComparison.OrdinalIgnoreCase) &&
            actions.Any(action => actionRegistry.Find(action.ActionId) is { } registered &&
                                  (registered.Definition.Surfaces & ActionSurface.QuickMenu) != 0 &&
                                  RequiresSelectedFiles(registered)))
        {
            selectedFiles = (explorerFileSelection ?? ServiceManager.RequiredServices.GetRequiredService<ExplorerFileSelection>())
                .GetSelection(source).Paths;
        }

        var window = new QuickMenuWindow(layout, process, selectedFiles.Count > 0,
            actionRegistry, (action, wasActive) => RunAsync(action, source, selectedFiles, wasActive), EditLayout);
        window.Closed += (_, _) =>
        {
            inputHook.MousePressed -= OnMousePressed;
            Volatile.Write(ref _menuHandle, 0);
            _window = null;
        };
        _window = window;
        window.ShowAt(anchor);
        if (!window.IsVisible) return;
        inputHook.MousePressed += OnMousePressed;
        if (window.TryGetPlatformHandle() is { Handle: var handle })
        {
            Volatile.Write(ref _menuHandle, handle);
            if (!window.IsActive) windowTool.SetForegroundWindow(handle);
        }

        void OnMousePressed(object? sender, MouseHookEventArgs args)
        {
            if ((ushort)args.Data.Button == 0) return;
            var point = new PixelPoint(args.Data.X, args.Data.Y);
            Dispatcher.UIThread.Post(() =>
            {
                if (configService.Config.mouseCapture) window.DismissOnOutsidePress(point);
            });
        }
    }

    internal async Task RunAsync(QuickMenuAction action, HWND source, IReadOnlyList<string> selectedFiles, bool wasActive)
    {
        var sourceExists = source != IntPtr.Zero && User32.IsWindow(source);
        if (wasActive && sourceExists && User32.GetForegroundWindow() != source)
            windowTool.SetForegroundWindow((nint)source);

        if (!sourceExists || User32.GetForegroundWindow() != source)
        {
            _ = notifications.NotifyAsync(Lang.Get("lang.kitopia.mouse_quick_menu"),
                Lang.Get("lang.kitopia.quick_menu.source_unavailable"), NotificationSeverity.Warning);
            return;
        }
        await DispatchActionAsync(action, source, selectedFiles);
    }

    internal async Task DispatchActionAsync(QuickMenuAction action, HWND source, IReadOnlyList<string> selectedFiles)
    {
        if (actionRegistry.Find(action.ActionId) is not { } registered ||
            (registered.Definition.Surfaces & ActionSurface.QuickMenu) == 0)
        {
            _ = notifications.NotifyAsync(Lang.Get("lang.kitopia.mouse_quick_menu"),
                Lang.Get("lang.kitopia.quick_menu.unavailable"), NotificationSeverity.Warning);
            return;
        }

        var values = new Dictionary<string, object?>
        {
            ["files"] = selectedFiles,
            ["sourceWindow"] = (nint)source
        };
        await actionRegistry.ExecuteAsync(action.ActionId,
            new ActionContext(ActionOrigin.QuickMenu, values));
    }

    private static bool RequiresSelectedFiles(IAction action) => action.Definition.Inputs.Any(input =>
        input.Type == ActionInputType.Files && (input.Required || input.RequestIfMissing));

    public void EditLayout() => EditLayout(null);

    private void EditLayout(string? processName)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => EditLayout(processName));
            return;
        }
        if (_editor is { } editor)
        {
            editor.Activate();
            return;
        }

        var config = configService.Config;
        var viewModel = new QuickMenuEditorViewModel(config.quickMenuLayout, config.quickMenuHotKey,
            processName, actionRegistry);
        _editor = new QuickMenuEditorWindow(viewModel, async layout =>
        {
            var originalLayout = config.quickMenuLayout;
            var originalHotkey = new HotKeyModel(config.quickMenuHotKey);
            config.quickMenuLayout = layout;
            try
            {
                var updatedHotkey = new HotKeyModel(config.quickMenuHotKey)
                {
                    ProcessScope = HotKeyProcessScope.Include,
                    ProcessNames = layout.GetConfiguredProcesses()
                };
                if (!hotkeys.Modify(updatedHotkey))
                {
                    config.quickMenuLayout = originalLayout;
                    hotkeys.Modify(originalHotkey);
                    _ = notifications.NotifyAsync(Lang.Get("lang.kitopia.mouse_quick_menu"),
                        Lang.Get("lang.kitopia.quick_menu.scope_update_failed"), NotificationSeverity.Warning);
                    return false;
                }

                await ConfigManger.SaveAsync(config.Name);
                return true;
            }
            catch
            {
                config.quickMenuLayout = originalLayout;
                hotkeys.Modify(originalHotkey);
                throw;
            }
        });
        _editor.Closed += (_, _) => _editor = null;
        _editor.Show();
    }
}
#endif
