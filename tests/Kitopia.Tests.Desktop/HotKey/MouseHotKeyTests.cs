using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.ViewModel.Pages;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.HotKey;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Translation;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Abstractions.TextSelection;
using Kitopia.Desktop.Services;
using Kitopia.Desktop.Startup;
using Kitopia.Desktop.ViewModels;
using Kitopia.Desktop.Windows;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;
using Serilog;
using SharpHook;
using SharpHook.Data;
using SharpHook.Testing;
using Vanara.PInvoke;
using MouseButton = Avalonia.Input.MouseButton;
using HookMouseButton = SharpHook.Data.MouseButton;

namespace KitopiaTest;

[TestClass]
[DoNotParallelize]
public sealed class MouseHotKeyTests
{
    [TestMethod]
    public Task Init_DoesNotOpenHotkeyWindow() => RunAsync(service =>
    {
        var openedWindows = 0;
        using var opened = Window.WindowOpenedEvent.AddClassHandler<Window>((_, _) => openedWindows++);

        service.Init();

        Assert.AreEqual(0, openedWindows);
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Register_MouseHotkey_CanDisableAndEnableAgain() => RunAsync(service =>
    {
        var model = new HotKeyModel { Type = HotKeyType.Mouse, IsEnabled = true, MouseButton = 1 };
        Assert.IsTrue(service.Register(model, _ => { }));
        Assert.IsTrue(service.IsActive(model.UUID));
        Assert.IsTrue(service.UnRegister(model.UUID));
        Assert.IsFalse(service.IsActive(model.UUID));
        model.IsEnabled = true;
        Assert.IsTrue(service.Modify(model));
        Assert.IsTrue(service.IsActive(model.UUID));
        Assert.IsTrue(service.Remove(model.UUID));
        Assert.IsNull(service.GetByUuid(model.UUID));
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow(HookMouseButton.Button1, MouseHookType.LeftButton)]
    [DataRow(HookMouseButton.Button2, MouseHookType.RightButton)]
    [DataRow(HookMouseButton.Button3, MouseHookType.MiddleButton)]
    [DataRow(HookMouseButton.Button4, MouseHookType.XButton1)]
    [DataRow(HookMouseButton.Button5, MouseHookType.XButton2)]
    public Task MousePressed_UsesConfiguredButtonAndReleaseCancelsHold(HookMouseButton button, MouseHookType configuredButton)
        => RunAsync(service =>
        {
            var model = new HotKeyModel
            {
                Type = HotKeyType.Mouse, IsEnabled = true, MouseButton = (ushort)configuredButton, PressTimeMillis = 5000
            };
            service.Register(model, _ => Assert.Fail("A released mouse button must not trigger."));
            var info = GetHotkey(model.UUID);
            var otherButton = button == HookMouseButton.Button1 ? HookMouseButton.Button2 : HookMouseButton.Button1;
            SendMouseEvent(otherButton, true);
            Assert.IsNull(info.Timer);
            SendMouseEvent(button, true);
            Assert.IsNotNull(info.Timer);
            Assert.IsTrue(info.Timer.IsEnabled);
            SendMouseEvent(otherButton, false);
            Assert.IsTrue(info.Timer.IsEnabled);
            SendMouseEvent(button, false);
            Assert.IsFalse(info.Timer.IsEnabled);
            return Task.CompletedTask;
        });

    [TestMethod]
    public Task Register_MenuKeyboardShortcut_RejectsExplorerPreviewChordButAcceptsDifferentModifiers() => RunAsync(service =>
    {
        var config = new KitopiaConfig { hasCompletedFirstRunSetup = true };
        ConfigManger.Configs[config.Name] = config;
        Assert.IsTrue(service.Register(config.mouseHotkey, _ => { }));
        var menu = config.quickMenuHotKey;
        menu.Type = HotKeyType.Keyboard;
        menu.SelectKey = EKey.空格;
        menu.IsEnabled = true;
        Assert.IsFalse(service.Register(menu, _ => { }));
        Assert.IsFalse(service.IsActive(menu.UUID));
        Assert.IsTrue(service.IsActive(config.mouseHotkey.UUID));

        Assert.IsTrue(service.Modify(new HotKeyModel(menu) { IsEnabled = true, IsSelectCtrl = true }));
        Assert.IsTrue(service.IsActive(menu.UUID));
        Assert.IsFalse(service.Modify(new HotKeyModel(config.mouseHotkey) { IsSelectCtrl = true }));
        Assert.IsTrue(service.IsActive(config.mouseHotkey.UUID));
        Assert.IsFalse(config.mouseHotkey.IsSelectCtrl);
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Modify_MouseHoldDuration_ReplacesPendingTimer() => RunAsync(service =>
    {
        var model = new HotKeyModel
        {
            Type = HotKeyType.Mouse, IsEnabled = true, MouseButton = 1, PressTimeMillis = 5000
        };
        service.Register(model, _ => { });
        SendMouseEvent(HookMouseButton.Button1, true);
        var oldTimer = GetHotkey(model.UUID).Timer!;
        model.PressTimeMillis = 2000;
        Assert.IsTrue(service.Modify(model));
        Assert.IsFalse(oldTimer.IsEnabled);
        SendMouseEvent(HookMouseButton.Button1, true);
        Assert.AreEqual(TimeSpan.FromMilliseconds(2000), GetHotkey(model.UUID).Timer!.Interval);
        SendMouseEvent(HookMouseButton.Button1, false);
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow(0, 0, false)]
    [DataRow(3, 0, false)]
    [DataRow(2, 3, false)]
    [DataRow(4, 0, true)]
    [DataRow(-4, 0, true)]
    [DataRow(3, 3, true)]
    public Task MouseReleased_DragMode_RequiresDistanceAndReportsReleasePosition(int deltaX, int deltaY, bool expected)
        => RunAsync(service =>
        {
            var model = new KitopiaConfig().selectionTranslationAutoHotKey;
            // Test drag distance independently of the real foreground window's fullscreen state.
            model.AllowInFullScreen = true;
            var invoked = 0;
            PixelPoint? triggerPosition = null;
            service.Register(model, hotkey => { invoked++; triggerPosition = hotkey.TriggerPosition; });
            SendMouseEvent(HookMouseButton.Button1, true, 100, 100);
            Assert.AreEqual(new PixelPoint(100, 100), GetHotkey(model.UUID).PressPosition);
            Assert.IsNull(GetHotkey(model.UUID).Timer);
            SendMouseEvent(HookMouseButton.Button1, false, (short)(100 + deltaX), (short)(100 + deltaY));
            Assert.AreEqual(expected ? 1 : 0, invoked);
            if (expected) Assert.AreEqual(new PixelPoint(100 + deltaX, 100 + deltaY), triggerPosition);
            Assert.IsNull(GetHotkey(model.UUID).PressPosition);
            SendMouseEvent(HookMouseButton.Button1, false, 500, 500);
            Assert.AreEqual(expected ? 1 : 0, invoked);
            return Task.CompletedTask;
        });

    [TestMethod]
    public Task MouseReleased_DragMode_UsesConfiguredButtonAndDistance() => RunAsync(service =>
    {
        var model = new HotKeyModel
        {
            Type = HotKeyType.Mouse, MouseTrigger = MouseHotKeyTrigger.DragRelease,
            MouseButton = 2, DragDistancePixels = 10, IsEnabled = true
        };
        var invoked = 0;
        service.Register(model, _ => invoked++);
        SendMouseEvent(HookMouseButton.Button1, true);
        SendMouseEvent(HookMouseButton.Button1, false, 20, 0);
        Assert.AreEqual(0, invoked);
        SendMouseEvent(HookMouseButton.Button2, true);
        SendMouseEvent(HookMouseButton.Button1, false, 20, 0);
        Assert.IsNotNull(GetHotkey(model.UUID).PressPosition);
        SendMouseEvent(HookMouseButton.Button2, false, 9, 0);
        Assert.AreEqual(0, invoked);
        SendMouseEvent(HookMouseButton.Button2, true);
        SendMouseEvent(HookMouseButton.Button2, false, 10, 0);
        Assert.AreEqual(1, invoked);
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow("disabled")]
    [DataRow("capture-disabled")]
    [DataRow("window-changed")]
    [DataRow("scope-changed")]
    [DataRow("modified")]
    public Task MouseReleased_DragMode_RevalidatesRegistrationAndScope(string change) => RunAsync(service =>
    {
        var model = new KitopiaConfig().selectionTranslationAutoHotKey;
        model.AllowInFullScreen = true;
        var invoked = 0;
        service.Register(model, _ => invoked++);
        SendMouseEvent(HookMouseButton.Button1, true);
        Assert.IsNotNull(GetHotkey(model.UUID).PressPosition);
        switch (change)
        {
            case "disabled": model.IsEnabled = false; break;
            case "window-changed": GetHotkey(model.UUID).PressWindow = default; break;
            case "scope-changed":
                model.ProcessScope = HotKeyProcessScope.Include;
                model.ProcessNames = ["kitopia-nonexistent-process"];
                break;
            case "modified":
                Assert.IsTrue(service.Modify(new HotKeyModel(model) { DragDistancePixels = 5 }));
                break;
        }
        SendMouseEvent(HookMouseButton.Button1, false, 100, 100, change != "capture-disabled");
        Assert.AreEqual(0, invoked);
        Assert.IsNull(GetHotkey(model.UUID).PressPosition);
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task MouseReleased_DragCallbackThrows_DoesNotEscapeDispatcher() => RunAsync(service =>
    {
        var model = new KitopiaConfig().selectionTranslationAutoHotKey;
        model.AllowInFullScreen = true;
        var invoked = false;
        service.Register(model, _ => { invoked = true; throw new InvalidOperationException("Test callback"); });
        SendMouseEvent(HookMouseButton.Button1, true);
        SendMouseEvent(HookMouseButton.Button1, false, 100, 100);
        Assert.IsTrue(invoked);
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow(HotKeyProcessScope.All)]
    [DataRow(HotKeyProcessScope.Exclude)]
    [DataRow(HotKeyProcessScope.Include)]
    public Task SelectionTranslation_ExcludeCurrentProcess_UpdatesAutomaticHotkeyScope(HotKeyProcessScope scope)
        => RunAsync(service =>
        {
            var config = new KitopiaConfig();
            ConfigManger.Configs["KitopiaConfig"] = config;
            var model = config.selectionTranslationAutoHotKey;
            model.ProcessScope = scope;
            model.ProcessNames = scope == HotKeyProcessScope.Include ? ["WINWORD.exe", "code"] : ["notepad"];
            service.Register(model, _ => { });
            using var hook = new SimpleGlobalHook();
            var translation = new SelectionTranslationService(hook, service, null!, null!,
                () => throw new InvalidOperationException("Excluding a process should not create a window."));
            typeof(SelectionTranslationService).GetField("_currentSelection", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(translation, new TextSelectionSnapshot("selected text", 1, "WINWORD.EXE", null));
            typeof(SelectionTranslationService).GetMethod("ExcludeCurrentProcess", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(translation, null);
            Assert.AreSame(model, service.GetByUuid(model.UUID));
            Assert.IsFalse(model.CanExecuteInProcess("winword"));
            Assert.AreEqual(scope == HotKeyProcessScope.Include ? HotKeyProcessScope.Include : HotKeyProcessScope.Exclude,
                model.ProcessScope);
            Assert.IsTrue(model.CanExecuteInProcess("code"));
            Assert.AreEqual(scope == HotKeyProcessScope.All, model.CanExecuteInProcess("notepad"));
            return Task.CompletedTask;
        });

    [TestMethod]
    public Task SelectionTranslation_ShowAt_RestoresTopmostThroughWindowService() => RunAsync(_ =>
    {
        var windowTool = DispatchProxy.Create<IWindowTool, TranslationWindowToolProxy>();
        var proxy = (TranslationWindowToolProxy)windowTool;
        var window = new SelectionTranslationWindow(new SelectionTranslationWindowViewModel(null!), windowTool);
        try
        {
            for (var index = 0; index < 3; index++)
            {
                if (index == 2) window.Hide();
                window.ShowAt(new PixelPoint(400, 300));
                Assert.AreEqual(index + 1, proxy.CallCount);
                Assert.AreEqual(window.TryGetPlatformHandle()!.Handle, proxy.LastHandle);
                Assert.IsTrue(window.IsVisible);
            }
        }
        finally
        {
            window.Close();
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task SelectionTranslation_HiddenWindow_SameSelectionReopens(bool escape) => RunAsync(async hotkeys =>
    {
        var config = new KitopiaConfig { language = "zh-CN" };
        ConfigManger.Configs["KitopiaConfig"] = config;
        using var hook = new SimpleGlobalHook();
        var foreground = (nint)User32.GetForegroundWindow();
        if (foreground == 0) foreground = 0x1234;
        var backend = new SelectionTranslationBackend { SourceWindow = foreground };
        SelectionTranslationWindow? window = null;
        var service = new SelectionTranslationService(hook, hotkeys, backend, backend, () =>
        {
            Assert.IsTrue(Dispatcher.UIThread.CheckAccess());
            Assert.IsNull(window, "Reopening a hidden window should not resolve it a second time.");
            return window = new SelectionTranslationWindow(new SelectionTranslationWindowViewModel(null!), new WindowToolServiceWindow());
        })
        {
            GetForegroundWindow = () => foreground
        };
        service.Start();
        try
        {
            Assert.IsNull(window);
            await service.TriggerAutomaticAsync(config.selectionTranslationAutoHotKey).WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            Assert.IsNotNull(window);
            Assert.IsTrue(window.IsVisible);
            Assert.AreEqual("translated text", window.ViewModel.TranslatedText);

            if (escape) window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            else window.ViewModel.CloseCommand.Execute(null);
            Assert.IsFalse(window.IsVisible);

            await service.TriggerAutomaticAsync(config.selectionTranslationAutoHotKey).WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(window.IsVisible);
            Assert.AreEqual("selected text", window.ViewModel.SourceText);
            Assert.AreEqual("translated text", window.ViewModel.TranslatedText);
            Assert.AreEqual(2, backend.TranslationCount);
            Assert.IsFalse(backend.ClipboardFallbackAllowed);
        }
        finally
        {
            service.Stop();
            Dispatcher.UIThread.RunJobs();
            window?.Close();
        }
    });

    [TestMethod]
    public Task SelectionTranslation_DictionaryResponse_DisplaysDetailsAfterRetryAndLanguageChange() => RunAsync(async hotkeys =>
    {
        var config = new KitopiaConfig { language = "zh-CN" };
        ConfigManger.Configs["KitopiaConfig"] = config;
        using var hook = new SimpleGlobalHook();
        const string dictionary = "serendipity\n/ˌserənˈdɪpəti/\n名词：机缘巧合\n例句：It was pure serendipity.\n这纯属机缘巧合。";
        var foreground = (nint)User32.GetForegroundWindow();
        if (foreground == 0) foreground = 0x1234;
        var backend = new SelectionTranslationBackend { SourceWindow = foreground, Translate = _ => Task.FromResult(dictionary) };
        var window = new SelectionTranslationWindow(new SelectionTranslationWindowViewModel(null!), new WindowToolServiceWindow());
        var service = new SelectionTranslationService(hook, hotkeys, backend, backend, () => window)
        {
            GetForegroundWindow = () => foreground
        };
        service.Start();
        try
        {
            await service.TriggerAutomaticAsync(config.selectionTranslationAutoHotKey).WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(window.IsVisible);
            Assert.AreEqual(dictionary, window.ViewModel.TranslatedText);

            window.ViewModel.RetryCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(dictionary, window.ViewModel.TranslatedText);
            Assert.AreEqual(2, backend.TranslationCount);

            window.ViewModel.TargetLanguage = TranslationTargetLanguage.English;
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(dictionary, window.ViewModel.TranslatedText);
            Assert.AreEqual(3, backend.TranslationCount);
            Assert.IsTrue(window.ViewModel.HasTranslation);
            Assert.IsFalse(window.ViewModel.IsLoading);
        }
        finally
        {
            service.Stop();
            Dispatcher.UIThread.RunJobs();
            window.Close();
        }
    });

    [TestMethod]
    [DataRow(620)]
    [DataRow(480)]
    public Task SelectionTranslation_LongText_KeepsActionsVisibleAndContentScrollable(int maximumHeight) => RunAsync(_ =>
    {
        var viewModel = new SelectionTranslationWindowViewModel(null!);
        var window = new SelectionTranslationWindow(viewModel, new WindowToolServiceWindow())
        {
            Width = 360,
            MaxHeight = maximumHeight
        };
        var longText = string.Join('\n', Enumerable.Repeat("A long paragraph with enough text to wrap across multiple lines. 长文本滚动测试。", 40));
        viewModel.BeginTranslation(longText, TranslationSourceLanguage.Auto, TranslationTargetLanguage.SimplifiedChinese);
        viewModel.SetTranslatedText(longText);
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var copy = window.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Command == viewModel.CopyTranslationCommand);
            var actionBar = (Control)copy.Parent!;
            var actionPosition = actionBar.TranslatePoint(default, window)!.Value;
            Assert.IsTrue(actionPosition.Y > 0);
            Assert.IsTrue(actionPosition.Y + actionBar.Bounds.Height <= window.ClientSize.Height - 10,
                "The bottom actions must fit inside the window, including its outer margin.");

            var viewers = window.GetVisualDescendants().OfType<ScrollViewer>()
                .Where(viewer => viewer.Content is TextBlock text && text.Classes.Contains("body")).ToArray();
            Assert.HasCount(2, viewers);
            foreach (var viewer in viewers)
            {
                Assert.IsTrue(viewer.Viewport.Height > 0);
                Assert.IsTrue(viewer.Extent.Height > viewer.Viewport.Height);
                var position = viewer.TranslatePoint(default, window)!.Value;
                Assert.IsTrue(position.Y + viewer.Bounds.Height <= actionPosition.Y,
                    "Scrollable text must not overlap the action bar.");
                viewer.Offset = new Vector(0, viewer.Extent.Height);
                Assert.IsTrue(viewer.Offset.Y > 0);
            }

            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            window.Close();
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task SelectionTranslation_VisibleCompletedSelection_DoesNotTranslateAgain() => RunAsync(async hotkeys =>
    {
        var config = new KitopiaConfig { language = "zh-CN" };
        ConfigManger.Configs["KitopiaConfig"] = config;
        using var hook = new SimpleGlobalHook();
        var foreground = (nint)User32.GetForegroundWindow();
        if (foreground == 0) foreground = 0x1234;
        var backend = new SelectionTranslationBackend { SourceWindow = foreground };
        var window = new SelectionTranslationWindow(new SelectionTranslationWindowViewModel(null!), new WindowToolServiceWindow());
        var service = new SelectionTranslationService(hook, hotkeys, backend, backend, () => window)
        {
            GetForegroundWindow = () => foreground
        };
        service.Start();
        try
        {
            await service.TriggerAutomaticAsync(config.selectionTranslationAutoHotKey).WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(window.IsVisible);
            Assert.IsTrue(window.ViewModel.CanExcludeCurrentProcess);

            await service.TriggerAutomaticAsync(config.selectionTranslationAutoHotKey).WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(window.IsVisible);
            Assert.AreEqual("translated text", window.ViewModel.TranslatedText);
            Assert.AreEqual(1, backend.TranslationCount);
            Assert.IsTrue(window.ViewModel.CanExcludeCurrentProcess);
        }
        finally
        {
            service.Stop();
            Dispatcher.UIThread.RunJobs();
            window.Close();
        }
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task SelectionTranslation_PendingTranslation_RepeatedTriggerStillCompletes(bool pinned) => RunAsync(async hotkeys =>
    {
        var config = new KitopiaConfig { language = "zh-CN" };
        ConfigManger.Configs["KitopiaConfig"] = config;
        using var hook = new SimpleGlobalHook();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var foreground = (nint)User32.GetForegroundWindow();
        if (foreground == 0) foreground = 0x1234;
        var backend = new SelectionTranslationBackend
        {
            SourceWindow = foreground,
            Translate = token =>
            {
                started.TrySetResult();
                return completed.Task.WaitAsync(token);
            }
        };
        var window = new SelectionTranslationWindow(new SelectionTranslationWindowViewModel(null!), new WindowToolServiceWindow());
        var service = new SelectionTranslationService(hook, hotkeys, backend, backend, () => window)
        {
            GetForegroundWindow = () => foreground
        };
        service.Start();
        try
        {
            var first = service.TriggerAutomaticAsync(config.selectionTranslationAutoHotKey);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(window.IsVisible);
            Assert.IsTrue(window.ViewModel.IsLoading);
            window.ViewModel.IsPinned = pinned;

            var second = service.TriggerAutomaticAsync(config.selectionTranslationAutoHotKey);
            completed.SetResult("translated text");
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(window.IsVisible);
            Assert.IsFalse(window.ViewModel.IsLoading);
            Assert.AreEqual("translated text", window.ViewModel.TranslatedText);
            Assert.AreEqual(pinned ? 1 : 2, backend.TranslationCount);
        }
        finally
        {
            service.Stop();
            Dispatcher.UIThread.RunJobs();
            window.Close();
        }
    });

    [TestMethod]
    public Task MousePressed_HeldUntilThreshold_InvokesRegisteredAction() => RunAsync(async service =>
    {
        var invoked = new TaskCompletionSource<HotKeyModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new HotKeyModel
        {
            Type = HotKeyType.Mouse, IsEnabled = true, MouseButton = 1, PressTimeMillis = 100
        };
        service.Register(model, hotkey => invoked.TrySetResult(hotkey));
        ConfigManger.Configs["KitopiaConfig"] = new KitopiaConfig { mouseCapture = true };
        try
        {
            RaiseMouseEvent(HookMouseButton.Button1, true);
            Assert.AreSame(model, await invoked.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsFalse(GetHotkey(model.UUID).Timer!.IsEnabled);
        }
        finally
        {
            ConfigManger.Configs.Clear();
        }
    });

    [TestMethod]
    public Task UnRegister_AfterModelChangesToKeyboard_UsesOriginalRegistration() => RunAsync(service =>
    {
        var model = new HotKeyModel { Type = HotKeyType.Mouse, IsEnabled = true, MouseButton = 1 };
        service.Register(model, _ => { });
        model.Type = HotKeyType.Keyboard;
        Assert.IsTrue(service.UnRegister(model.UUID));
        Assert.IsFalse(service.IsActive(model.UUID));
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Modify_DisabledShortcut_UpdatesScopeWithoutEnabling() => RunAsync(service =>
    {
        var model = new HotKeyModel { Type = HotKeyType.Keyboard, IsEnabled = false, SelectKey = EKey.K };
        service.Register(model, _ => Assert.Fail("Disabled shortcut must not fire."));
        model.ProcessScope = HotKeyProcessScope.Include;
        model.ProcessNames = ["explorer"];
        Assert.IsTrue(service.Modify(model));
        Assert.IsFalse(service.IsActive(model.UUID));
        Assert.AreEqual(HotKeyProcessScope.Include, service.GetByUuid(model.UUID)!.ProcessScope);
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow((ushort)0x41, EventMask.None, true)]
    [DataRow((ushort)0x41, EventMask.Shift, true)]
    [DataRow((ushort)0x41, EventMask.CapsLock, true)]
    [DataRow((ushort)0x41, EventMask.Ctrl, false)]
    [DataRow((ushort)0x41, EventMask.Alt, false)]
    [DataRow((ushort)0x41, EventMask.Meta, false)]
    [DataRow((ushort)0x41, EventMask.SimulatedEvent, true)]
    [DataRow((ushort)0x41, EventMask.SimulatedEvent | EventMask.Shift | EventMask.NumLock, true)]
    [DataRow((ushort)0x41, EventMask.SimulatedEvent | EventMask.Ctrl, false)]
    [DataRow((ushort)0xE7, EventMask.SimulatedEvent, false)]
    [DataRow((ushort)0xE7, EventMask.None, false)]
    [DataRow((ushort)0x25, EventMask.None, false)]
    [DataRow((ushort)0x0D, EventMask.None, false)]
    [DataRow((ushort)0x08, EventMask.None, false)]
    [DataRow((ushort)0x2E, EventMask.None, false)]
    [DataRow((ushort)0x70, EventMask.None, false)]
    public Task KeyboardHook_AnyCharacter_OnlySuppressesTextAndPreservesFirstCharacter(
        ushort key, EventMask mask, bool expected) => RunAsync(service =>
    {
        string? text = null;
        var model = new HotKeyModel { IsEnabled = true, SelectKey = EKey.任意键 };
        Assert.IsTrue(service.Register(model, hotkey => text = hotkey.TriggerText));
        Assert.AreEqual(0, GetHotkey(model.UUID).Id);
        var pressed = typeof(HotKeyImpl).GetMethod("OnKeyPressed", BindingFlags.NonPublic | BindingFlags.Static)!;
        var released = typeof(HotKeyImpl).GetMethod("OnKeyReleased", BindingFlags.NonPublic | BindingFlags.Static)!;
        var input = new UioHookEvent { Mask = mask, Keyboard = new KeyboardEventData { RawCode = key } };
        var args = new KeyboardHookEventArgs(input);
        try
        {
            pressed.Invoke(null, [null, args]);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(expected, args.SuppressEvent);
            Assert.AreEqual(expected, !string.IsNullOrEmpty(text));
            if (expected && mask is EventMask.Shift or EventMask.CapsLock)
                Assert.AreEqual(text!.ToUpperInvariant(), text);
        }
        finally
        {
            released.Invoke(null, [null, new KeyboardHookEventArgs(input)]);
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task ExplorerSearch_NoFilesystemContext_ReturnsSuppressedTextThroughSimulator() => RunAsync(_ =>
    {
        var originalServices = ServiceManager.Services;
        var simulator = new TestGlobalHook();
        using var services = new ServiceCollection()
            .AddSingleton<ExplorerFileSelection>()
            .AddSingleton<IEventSimulator>(simulator)
            .BuildServiceProvider();
        try
        {
            ServiceManager.Services = services;
            // The headless window has no native Explorer folder; no real keyboard input is emitted.
            var search = new SearchWindowService(services);
            search.ShowExplorerSearch(new HotKeyModel
            {
                SelectKey = EKey.任意键, TriggerText = "A"
            });
            CollectionAssert.AreEqual(new[] { "A" }, simulator.SimulatedText.ToArray());
            search.ShowExplorerSearch(new HotKeyModel { SelectKey = EKey.K });
            Assert.HasCount(1, simulator.SimulatedText);
        }
        finally
        {
            ServiceManager.Services = originalServices;
            simulator.Dispose();
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task KeyboardHook_ExcludedProcess_PassesThroughAndIncludedRuleTriggersOnce() => RunAsync(service =>
    {
        var invoked = 0;
        var model = new HotKeyModel
        {
            Type = HotKeyType.Keyboard, IsEnabled = true, SelectKey = EKey.空格,
            ProcessScope = HotKeyProcessScope.Include, ProcessNames = ["kitopia-nonexistent-process"]
        };
        service.Register(model, _ => invoked++);
        var pressed = typeof(HotKeyImpl).GetMethod("OnKeyPressed", BindingFlags.NonPublic | BindingFlags.Static)!;
        var released = typeof(HotKeyImpl).GetMethod("OnKeyReleased", BindingFlags.NonPublic | BindingFlags.Static)!;
        KeyboardHookEventArgs Key() => new(new UioHookEvent
        {
            Keyboard = new KeyboardEventData { KeyCode = KeyCode.VcSpace, RawCode = (ushort)EKey.空格 }
        });
        var blocked = Key();
        pressed.Invoke(null, [null, blocked]);
        Dispatcher.UIThread.RunJobs();
        Assert.IsFalse(blocked.SuppressEvent);
        Assert.AreEqual(0, invoked);
        model.ProcessScope = HotKeyProcessScope.Exclude;
        service.Modify(model);
        var allowed = Key();
        pressed.Invoke(null, [null, allowed]);
        pressed.Invoke(null, [null, Key()]);
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(allowed.SuppressEvent);
        Assert.AreEqual(1, invoked);
        var release = Key();
        released.Invoke(null, [null, release]);
        Assert.IsTrue(release.SuppressEvent);
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow(MouseHotKeyTrigger.Hold)]
    [DataRow(MouseHotKeyTrigger.DragRelease)]
    public Task MousePressed_OutsideProcessScope_DoesNotArmTrigger(MouseHotKeyTrigger trigger) => RunAsync(service =>
    {
        var model = new HotKeyModel
        {
            Type = HotKeyType.Mouse, IsEnabled = true, MouseButton = 1,
            MouseTrigger = trigger,
            ProcessScope = HotKeyProcessScope.Include, ProcessNames = ["kitopia-nonexistent-process"]
        };
        service.Register(model, _ => Assert.Fail("Out-of-scope shortcut must not fire."));
        SendMouseEvent(HookMouseButton.Button1, true);
        Assert.IsNull(GetHotkey(model.UUID).Timer);
        Assert.IsNull(GetHotkey(model.UUID).PressPosition);
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task MouseWarning_CaptureAndHookStateChanges_UpdateBothSurfaces(bool editor) => RunAsync(async _ =>
    {
        var config = new KitopiaConfig { mouseCapture = false };
        ConfigManger.Configs["KitopiaConfig"] = config;
        var originalServices = ServiceManager.Services;
        using var hook = new SimpleGlobalHook(globalHookProvider: new TestProvider());
        var configService = new RecordingConfigService();
        using var services = new ServiceCollection().AddSingleton(hook)
            .AddSingleton<IConfigService>(configService).BuildServiceProvider();
        ServiceManager.Services = services;
        var model = new HotKeyModel { Type = HotKeyType.Mouse, MouseButton = 1, IsEnabled = true };
        var window = editor
            ? new HotKeyEditorWindow(model)
            : new Window { Content = new HotKeyShow { HotKeyModel = model }, Width = 540, Height = 320 };
        try
        {
            window.Show();
            window.UpdateLayout();
            var warning = window.GetVisualDescendants().OfType<MouseHotKeyWarning>().Single();
            var captureWarning = warning.FindControl<TextBlock>("CaptureWarning")!;
            var hookWarning = warning.FindControl<TextBlock>("HookWarning")!;
            var enableButton = warning.FindControl<Button>("EnableCaptureButton")!;
            Assert.IsTrue(warning.IsVisible);
            Assert.IsTrue(captureWarning.IsVisible);
            Assert.IsTrue(hookWarning.IsVisible);
            Assert.IsTrue(model.IsEnabled, "An unavailable mouse hook must preserve the enabled preference.");

            if (!editor)
            {
                Assert.IsTrue(warning.Bounds.Height <= 34, "The compact warning must fit in the hotkey row.");
                var indicator = warning.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "WarningIndicator");
                var openedCount = 0;
                var closedCount = 0;
                indicator.Flyout!.Opened += (_, _) => openedCount++;
                indicator.Flyout.Closed += (_, _) => closedCount++;
                var position = indicator.TranslatePoint(new Point(14, 14), window)!.Value;
                window.MouseMove(position);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(indicator.Flyout!.IsOpen);
                Assert.IsTrue(enableButton.GetVisualAncestors().OfType<FlyoutPresenter>().Any());

                for (var index = 0; index < 8; index++)
                {
                    window.MouseMove(position + new Vector(index % 2, 0));
                    await Task.Delay(100);
                }
                Assert.IsTrue(indicator.IsPointerOver, "The flyout overlay must not intercept hover input over its indicator.");
                Assert.IsTrue(indicator.Flyout.IsOpen, "Hovering over the indicator must keep the card open.");
                Assert.AreEqual(1, openedCount, "The card must not repeatedly reopen while the pointer stays on its indicator.");
                Assert.AreEqual(0, closedCount);

                var popup = TopLevel.GetTopLevel(enableButton)!;
                window.MouseMove(new Point(window.Width - 10, window.Height - 10));
                popup.MouseMove(enableButton.TranslatePoint(new Point(10, 10), popup)!.Value);
                await Task.Delay(350);
                Assert.IsTrue(indicator.Flyout.IsOpen, "Moving onto the warning must keep its button clickable.");

                popup.MouseMove(new Point(-20, -20));
                window.MouseMove(new Point(window.Width - 10, window.Height - 10));
                await Task.Delay(350);
                Assert.IsFalse(indicator.Flyout.IsOpen, "Leaving both warning surfaces must dismiss the card.");

                window.MouseMove(position);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(indicator.Flyout.IsOpen);
            }

            Assert.IsTrue(enableButton.IsVisible);
            Assert.AreEqual(StandardCursorType.Arrow.ToString(), captureWarning.Cursor?.ToString());
            Assert.AreEqual(StandardCursorType.Hand.ToString(), enableButton.Cursor?.ToString());
            var buttonHost = TopLevel.GetTopLevel(enableButton)!;
            buttonHost.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Assert.IsTrue(enableButton.Bounds.Width > 0);
            var buttonPosition = enableButton.TranslatePoint(new Point(enableButton.Bounds.Width / 2, enableButton.Bounds.Height / 2), buttonHost)!.Value;
            buttonHost.MouseMove(buttonPosition);
            if (!editor)
                Assert.IsTrue(warning.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "WarningIndicator").Flyout!.IsOpen,
                    $"Host: {buttonHost.GetType().Name}; point: {buttonPosition}; bounds: {enableButton.Bounds}; visible: {enableButton.IsEffectivelyVisible}");
            buttonHost.MouseDown(buttonPosition, MouseButton.Left);
            buttonHost.MouseUp(buttonPosition, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(config.mouseCapture);
            Assert.AreEqual(nameof(KitopiaConfig), configService.SavedKey);
            Assert.IsFalse(enableButton.IsVisible);
            Assert.IsFalse(captureWarning.IsVisible);
            Assert.IsTrue(warning.IsVisible, "Capture alone is insufficient while the hook is stopped.");

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            hook.HookEnabled += (_, _) => started.TrySetResult();
            var running = hook.RunAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(warning.IsVisible);

            config.mouseCapture = false;
            config.OnConfigChanged(this, nameof(KitopiaConfig.mouseCapture), false);
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(warning.IsVisible);
            Assert.IsTrue(captureWarning.IsVisible);
            Assert.IsFalse(hookWarning.IsVisible);

            enableButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(warning.IsVisible);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            hook.HookDisabled += (_, _) => stopped.TrySetResult();
            hook.Stop();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(warning.IsVisible);
            Assert.IsFalse(captureWarning.IsVisible);
            Assert.IsTrue(hookWarning.IsVisible);

            if (editor)
            {
                window.FindControl<RadioButton>("KeyBoard")!.IsChecked = true;
            }
            else
            {
                model.Type = HotKeyType.Keyboard;
            }
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(warning.IsVisible, "Keyboard hotkeys do not require mouse capture.");
        }
        finally
        {
            window.Close();
            ServiceManager.Services = originalServices;
        }
    });

    [TestMethod]
    public Task CompactControl_EditDisabledShortcut_OpensEditorWithoutEnabling() => RunAsync(_ =>
    {
        var model = new HotKeyModel
        {
            IsEnabled = false, SelectKey = EKey.空格, ProcessScope = HotKeyProcessScope.Include, ProcessNames = ["explorer"]
        };
        var recorder = new RecordingHotkeys { Existing = model };
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IHotKetImpl>(recorder).BuildServiceProvider();
        try
        {
            ServiceManager.Services = services;
            var control = new HotKeyShow { HotKeyModel = model };
            control.EditHotKey.Execute(null);
            Assert.AreEqual(model.UUID, recorder.RequestedUuid);
            Assert.IsFalse(model.IsEnabled);
            Assert.IsNull(recorder.Modified);
            StringAssert.Contains(control.ScopeDescription, "explorer");
            var disabledScope = control.ScopeDescription;
            control.ToggleHotKey.Execute(null);
            Assert.IsTrue(model.IsEnabled);
            Assert.AreNotSame(model, recorder.Modified);
            Assert.AreEqual(model.UUID, recorder.Modified!.UUID);
            Assert.AreNotEqual(disabledScope, control.ScopeDescription);
        }
        finally { ServiceManager.Services = originalServices; }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Editor_RecordOnly_ReturnsGestureWithoutGlobalRegistration() => RunAsync(async _ =>
    {
        var recorder = new RecordingHotkeys();
        var original = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IHotKetImpl>(recorder).BuildServiceProvider();
        var owner = new Window();
        try
        {
            ServiceManager.Services = services;
            owner.Show();
            var window = new HotKeyEditorWindow();
            var result = window.ShowDialog<string?>(owner);
            Assert.IsFalse(window.FindControl<Border>("ScopeSettings")!.IsVisible);
            Assert.IsFalse(window.FindControl<Grid>("AnyKeySettings")!.IsVisible);
            window.FindControl<Border>("MouseCaptureArea")!.Focus();
            window.KeyPress(Key.S, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.S, "s");
            window.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var gesture = KeyGesture.Parse((await result.WaitAsync(TimeSpan.FromSeconds(2)))!);
            Assert.AreEqual(Key.S, gesture.Key);
            Assert.AreEqual(KeyModifiers.Control | KeyModifiers.Shift, gesture.KeyModifiers);
            Assert.IsNull(recorder.Modified);
        }
        finally { owner.Close(); ServiceManager.Services = original; }
    });

    [TestMethod]
    public Task Editor_AnyCharacter_CanSelectSaveAndReplaceWithFixedKey() => RunAsync(_ =>
    {
        var recorder = new RecordingHotkeys();
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IHotKetImpl>(recorder).BuildServiceProvider();
        var model = new HotKeyModel { IsEnabled = false, SelectKey = EKey.K, IsSelectAlt = true };
        var window = new HotKeyEditorWindow(model);
        try
        {
            ServiceManager.Services = services;
            window.Show();
            var anyKey = window.FindControl<ToggleSwitch>("AnyKey")!;
            var captureHint = window.FindControl<TextBlock>("CaptureHint")!;
            Assert.AreEqual(Kitopia.Feature.Localization.Lang.Get("lang.kitopia.hotkeys.capture_keyboard_hint"), captureHint.Text);
            anyKey.IsChecked = true;
            Assert.AreEqual(Kitopia.Feature.Localization.Lang.Get("lang.kitopia.hotkeys.capture_any_key_hint"), captureHint.Text);
            window.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsNotNull(recorder.Modified);
            Assert.AreEqual(EKey.任意键, recorder.Modified.SelectKey);
            Assert.IsFalse(recorder.Modified.IsSelectAlt);
            Assert.IsFalse(recorder.Modified.IsEnabled);
        }
        finally
        {
            window.Close();
            ServiceManager.Services = originalServices;
        }
        window = new HotKeyEditorWindow(new HotKeyModel { SelectKey = EKey.任意键 });
        try
        {
            window.Show();
            var anyKey = window.FindControl<ToggleSwitch>("AnyKey")!;
            var captureHint = window.FindControl<TextBlock>("CaptureHint")!;
            Assert.AreEqual(Kitopia.Feature.Localization.Lang.Get("lang.kitopia.hotkeys.capture_any_key_hint"), captureHint.Text);
            anyKey.IsChecked = false;
            Assert.AreEqual(Kitopia.Feature.Localization.Lang.Get("lang.kitopia.hotkeys.capture_keyboard_hint"), captureHint.Text);
            Assert.AreEqual(Kitopia.Feature.Localization.Lang.Get(EKey.未设置),
                window.FindControl<HotKeyShowItme>("KeyName")!.Content);
            window.FindControl<Border>("MouseCaptureArea")!.Focus();
            window.KeyPress(Key.K, RawInputModifiers.None, PhysicalKey.K, "k");
            Assert.IsFalse(anyKey.IsChecked == true);
            Assert.AreEqual(Kitopia.Feature.Localization.Lang.Get(EKey.K),
                window.FindControl<HotKeyShowItme>("KeyName")!.Content);
            var mouseOption = window.FindControl<RadioButton>("Mouse")!;
            mouseOption.IsChecked = true;
            mouseOption.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(Kitopia.Feature.Localization.Lang.Get("lang.kitopia.hotkeys.capture_mouse_hint"), captureHint.Text);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Editor_ProcessPicker_DoesNotReplaceShortcut() => RunAsync(_ =>
    {
        var recorder = new RecordingHotkeys();
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IHotKetImpl>(recorder)
            .AddSingleton<IProcessPicker>(new ProcessPicker("explorer.exe")).BuildServiceProvider();
        var model = new HotKeyModel { IsEnabled = false, SelectKey = EKey.K };
        var window = new HotKeyEditorWindow(model);
        try
        {
            ServiceManager.Services = services;
            window.Show();
            window.FindControl<ComboBox>("ProcessScope")!.SelectedIndex = (int)HotKeyProcessScope.Include;
            window.FindControl<Button>("AddProcessButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsNotNull(recorder.Modified);
            CollectionAssert.AreEqual(new[] { "explorer" }, recorder.Modified.ProcessNames);
            Assert.AreEqual(EKey.K, recorder.Modified.SelectKey);
            Assert.IsFalse(recorder.Modified.IsEnabled);
        }
        finally
        {
            window.Close();
            ServiceManager.Services = originalServices;
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Editor_DragMode_SavesTriggerDistanceAndKeepsDisabledState() => RunAsync(_ =>
    {
        var recorder = new RecordingHotkeys();
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IHotKetImpl>(recorder).BuildServiceProvider();
        var model = new KitopiaConfig().selectionTranslationAutoHotKey;
        model.IsEnabled = false;
        var window = new HotKeyEditorWindow(model);
        try
        {
            ServiceManager.Services = services;
            window.Show();
            var trigger = window.FindControl<ComboBox>("MouseTrigger")!;
            Assert.AreEqual((int)MouseHotKeyTrigger.DragRelease, trigger.SelectedIndex);
            Assert.IsFalse(window.FindControl<Grid>("HoldSettings")!.IsVisible);
            Assert.IsTrue(window.FindControl<Grid>("DragSettings")!.IsVisible);
            trigger.SelectedIndex = (int)MouseHotKeyTrigger.Hold;
            Assert.IsTrue(window.FindControl<Grid>("HoldSettings")!.IsVisible);
            trigger.SelectedIndex = (int)MouseHotKeyTrigger.DragRelease;
            window.FindControl<NumericUpDown>("DragDistance")!.Value = 8;
            window.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsNotNull(recorder.Modified);
            Assert.AreEqual(MouseHotKeyTrigger.DragRelease, recorder.Modified.MouseTrigger);
            Assert.AreEqual((ushort)8, recorder.Modified.DragDistancePixels);
            Assert.IsFalse(recorder.Modified.IsEnabled);
            Assert.AreEqual((ushort)4, model.DragDistancePixels);
        }
        finally
        {
            window.Close();
            ServiceManager.Services = originalServices;
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow(HotKeyType.Keyboard, HotKeyType.Mouse)]
    [DataRow(HotKeyType.Mouse, HotKeyType.Mouse)]
    [DataRow(HotKeyType.Mouse, HotKeyType.Keyboard)]
    public Task Editor_Save_PersistsSelectedTypeButtonAndDuration(HotKeyType originalType, HotKeyType selectedType) => RunAsync(_ =>
    {
        var recorder = new RecordingHotkeys();
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IHotKetImpl>(recorder)
            .AddSingleton<IProcessPicker>(new ProcessPicker("explorer.exe", "CODE.exe", "explorer")).BuildServiceProvider();
        var model = new HotKeyModel { Type = originalType, MouseButton = 1, SelectKey = EKey.Q };
        var window = new HotKeyEditorWindow(model);
        try
        {
            ServiceManager.Services = services;
            window.Show();
            var selectedOption = window.FindControl<RadioButton>(selectedType == HotKeyType.Mouse ? "Mouse" : "KeyBoard")!;
            selectedOption.IsChecked = true;
            selectedOption.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<Slider>("Slider")!.Value = 2300;
            window.FindControl<ComboBox>("ProcessScope")!.SelectedIndex = (int)HotKeyProcessScope.Exclude;
            for (var i = 0; i < 3; i++)
                window.FindControl<Button>("AddProcessButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            if (selectedType == HotKeyType.Mouse)
            {
                var area = window.FindControl<Border>("MouseCaptureArea")!;
                var point = area.TranslatePoint(new Point(area.Bounds.Width / 2, area.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.XButton1);
                window.MouseUp(point, MouseButton.XButton1);
            }
            else
            {
                window.KeyPress(Key.K, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.K, "K");
            }
            var save = window.FindControl<Button>("SaveButton")!;
            var savePoint = save.TranslatePoint(new Point(save.Bounds.Width / 2, save.Bounds.Height / 2), window)!.Value;
            window.MouseDown(savePoint, MouseButton.Left);
            window.MouseUp(savePoint, MouseButton.Left);
            Assert.IsNotNull(recorder.Modified);
            Assert.AreEqual(selectedType, recorder.Modified.Type);
            Assert.AreEqual(HotKeyProcessScope.Exclude, recorder.Modified.ProcessScope);
            CollectionAssert.AreEqual(new[] { "explorer", "CODE" }, recorder.Modified.ProcessNames);
            if (selectedType == HotKeyType.Mouse)
            {
                Assert.AreEqual((ushort)MouseHookType.XButton1, recorder.Modified.MouseButton);
                Assert.AreEqual((ushort)2300, recorder.Modified.PressTimeMillis);
            }
            else
            {
                Assert.AreEqual(EKey.K, recorder.Modified.SelectKey);
                Assert.IsTrue(recorder.Modified.IsSelectCtrl);
                Assert.IsTrue(recorder.Modified.IsSelectShift);
            }
            Assert.IsFalse(window.IsVisible);
        }
        finally
        {
            window.Close();
            ServiceManager.Services = originalServices;
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Editor_ProcessTags_AddCancelAndRemove_SavesCorrectly() => RunAsync(_ =>
    {
        var recorder = new RecordingHotkeys();
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IHotKetImpl>(recorder)
            .AddSingleton<IProcessPicker>(new ProcessPicker("custom-app.exe", null, "pending-app.exe")).BuildServiceProvider();
        var model = new HotKeyModel
        {
            IsEnabled = true,
            SelectKey = EKey.A,
            ProcessScope = HotKeyProcessScope.Include,
            ProcessNames = ["notepad.exe"]
        };
        var window = new HotKeyEditorWindow(model);
        try
        {
            ServiceManager.Services = services;
            window.Show();
            var tagsControl = window.FindControl<ItemsControl>("ProcessTagsControl")!;
            Assert.IsNotNull(tagsControl.ItemsSource);
            var initialTags = ((System.Collections.IEnumerable)tagsControl.ItemsSource).Cast<string>().ToList();
            CollectionAssert.AreEqual(new[] { "notepad" }, initialTags);

            var addButton = window.FindControl<Button>("AddProcessButton")!;
            addButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            addButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var updatedTags = ((System.Collections.IEnumerable)tagsControl.ItemsSource).Cast<string>().ToList();
            CollectionAssert.AreEqual(new[] { "notepad", "custom-app" }, updatedTags);
            addButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            tagsControl.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext as string == "notepad")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.IsNotNull(recorder.Modified);
            CollectionAssert.AreEqual(new[] { "custom-app", "pending-app" }, recorder.Modified.ProcessNames);
        }
        finally
        {
            window.Close();
            ServiceManager.Services = originalServices;
        }
        return Task.CompletedTask;
    });

    private sealed class ProcessPicker(params string?[] choices) : IProcessPicker
    {
        private readonly Queue<string?> _choices = new(choices);
        public Task<string?> PickProcessAsync(string title, object? owner = null, CancellationToken cancellationToken = default)
        {
            Assert.IsInstanceOfType<HotKeyEditorWindow>(owner);
            return Task.FromResult(_choices.Dequeue());
        }
    }

    private static HotKeyImpl.HotkeyInfo GetHotkey(string uuid) =>
        ((ConcurrentDictionary<string, HotKeyImpl.HotkeyInfo>)typeof(HotKeyImpl)
            .GetField("HotKeys", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!)[uuid];

    private static void SendMouseEvent(HookMouseButton button, bool pressed, short x = 0, short y = 0, bool capture = true)
    {
        ConfigManger.Configs["KitopiaConfig"] = new KitopiaConfig { mouseCapture = capture };
        try
        {
            RaiseMouseEvent(button, pressed, x, y);
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            ConfigManger.Configs.Clear();
        }
    }

    [TestMethod]
    public Task Modify_NewSettings_CommitsOnceAndKeepsBoundModel() => RunAsync(service =>
    {
        var messages = new List<HotKeyChanged>();
        WeakReferenceMessenger.Default.Register<HotKeyChanged>(messages, static (recipient, message) =>
            ((List<HotKeyChanged>)recipient).Add(message));
        try
        {
            var model = new HotKeyModel { Type = HotKeyType.Mouse, MouseButton = 1, IsEnabled = true };
            service.Register(model, _ => { });
            messages.Clear();
            var candidate = new HotKeyModel(model) { MouseButton = 2, PressTimeMillis = 750 };
            Assert.IsTrue(service.Modify(candidate));
            Assert.AreSame(model, service.GetByUuid(model.UUID));
            Assert.AreEqual((ushort)2, model.MouseButton);
            Assert.AreEqual((ushort)750, model.PressTimeMillis);
            Assert.HasCount(1, messages);
            Assert.AreEqual(HotKeyChangeKind.Updated, messages[0].Kind);
        }
        finally { WeakReferenceMessenger.Default.UnregisterAll(messages); }
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow("future", false, false)]
    [DataRow("broken", true, false)]
    [DataRow("io", false, false)]
    [DataRow("io", true, true)]
    [DataRow("future", false, true)]
    public Task ModifyAndDisable_MappedSaveFails_PreserveRegistrationAndSuppressUpdates(
        string failure, bool deferred, bool firstRun) => RunAsync(service =>
    {
        var key = $"hotkey-{Guid.NewGuid():N}";
        var path = KitopiaPaths.GetConfigFilePath(key);
        var messages = new List<HotKeyChanged>();
        try
        {
            if (firstRun) ConfigManger.Configs[nameof(KitopiaConfig)] = new KitopiaConfig();
            if (failure == "future") File.WriteAllText(path, "{\"ConfigVersion\":99999,\"unknown\":true}");
            if (failure == "broken") File.WriteAllText(path, "broken");
            var config = (KitopiaConfig)ConfigManger.LoadConfig(key, new KitopiaConfig(), useDefaultsOnInvalidJson: true);
            var originalJson = File.ReadAllText(path);
            var model = config.selectionTranslationAutoHotKey;
            var callback = new Action<HotKeyModel>(_ => { });
            Assert.IsTrue(deferred ? service.RegisterDeferred(model, callback) : service.Register(model, callback));
            var originalStatus = service.GetStatus(model.UUID);
            var changes = 0;
            var saves = 0;
            var properties = 0;
            config.ConfigChanged += (_, _) => changes++;
            model.PropertyChanged += (_, _) => properties++;
            WeakReferenceMessenger.Default.Register<HotKeyChanged>(messages, static (recipient, message) =>
                ((List<HotKeyChanged>)recipient).Add(message));
            WeakReferenceMessenger.Default.Register<string, string>(messages, "ConfigSave", (_, _) => saves++);
            var candidate = new HotKeyModel(model)
            {
                MouseButton = 2, DragDistancePixels = 12, ProcessScope = HotKeyProcessScope.Include,
                ProcessNames = ["notepad"]
            };
            using (failure == "io" ? File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            {
                Assert.AreEqual(HotKeyEditResult.SaveFailed, service.ModifyWithResult(candidate));
                Assert.IsFalse(service.Modify(candidate));
                Assert.IsFalse(service.UnRegister(model.UUID));
                Assert.AreEqual(0, properties, "Rejected candidates must not publish bound property changes.");
                Assert.IsFalse(service.Register(candidate, _ => Assert.Fail("Rejected callback was installed.")));
                Assert.AreSame(callback, GetHotkey(model.UUID).CallBack);
                model.MouseButton = 3;
                Assert.IsFalse(service.Modify(model), "Legacy in-place edits must also roll back.");
            }
            Assert.AreSame(model, service.GetByUuid(model.UUID));
            Assert.AreSame(model, config.selectionTranslationAutoHotKey);
            Assert.IsTrue(model.IsEnabled);
            Assert.AreEqual((ushort)1, model.MouseButton);
            Assert.AreEqual((ushort)4, model.DragDistancePixels);
            Assert.AreEqual(HotKeyProcessScope.All, model.ProcessScope);
            Assert.IsEmpty(model.ProcessNames);
            Assert.AreEqual(originalStatus, service.GetStatus(model.UUID));
            Assert.AreEqual(deferred, GetHotkey(model.UUID).IsDeferred);
            Assert.AreEqual(!deferred, service.IsActive(model.UUID));
            Assert.AreEqual(0, changes);
            Assert.AreEqual(0, saves);
            Assert.IsEmpty(messages);
            Assert.AreEqual(originalJson, File.ReadAllText(path));
            Assert.IsFalse(File.Exists(path + ".bak"));

            var scenario = new HotKeyModel { MainName = "Kitopia情景", Type = HotKeyType.Mouse, MouseButton = 1, IsEnabled = true };
            Assert.IsTrue(service.Register(scenario, _ => { }));
            messages.Clear();
            Assert.IsTrue(service.Modify(new HotKeyModel(scenario) { MouseButton = 2 }));
            Assert.AreEqual((ushort)2, scenario.MouseButton);
            Assert.AreEqual(new HotKeyChanged(scenario.UUID, HotKeyChangeKind.Updated), messages.Single());
            Assert.AreEqual(0, saves);
        }
        finally
        {
            WeakReferenceMessenger.Default.UnregisterAll(messages);
            ConfigManger.RemoveConfig(key);
            File.Delete(path);
            File.Delete(path + ".bak");
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Modify_MappedObserverThrows_KeepsCommittedModelAndRegistration(bool deferred) => RunAsync(service =>
    {
        var key = $"hotkey-{Guid.NewGuid():N}";
        var path = KitopiaPaths.GetConfigFilePath(key);
        var messages = new List<HotKeyChanged>();
        try
        {
            var config = (KitopiaConfig)ConfigManger.LoadConfig(key, new KitopiaConfig());
            var model = config.selectionTranslationAutoHotKey;
            Assert.IsTrue(deferred ? service.RegisterDeferred(model, _ => { }) : service.Register(model, _ => { }));
            var changes = new List<ConfigChangedArgs>();
            config.ConfigChanged += (_, args) =>
            {
                changes.Add(args);
                throw new InvalidOperationException("config observer");
            };
            WeakReferenceMessenger.Default.Register<HotKeyChanged>(messages, static (recipient, message) =>
            {
                ((List<HotKeyChanged>)recipient).Add(message);
                throw new InvalidOperationException("hotkey observer");
            });
            var candidate = new HotKeyModel(model) { MouseButton = 2 };
            Assert.IsTrue(service.Modify(candidate));
            Assert.AreSame(model, config.selectionTranslationAutoHotKey);
            Assert.AreSame(model, service.GetByUuid(model.UUID));
            Assert.AreEqual((ushort)2, model.MouseButton);
            Assert.AreEqual(!deferred, service.IsActive(model.UUID));
            Assert.AreEqual(deferred, GetHotkey(model.UUID).IsDeferred);
            Assert.AreEqual(nameof(config.selectionTranslationAutoHotKey), changes.Single().Name);
            Assert.AreSame(model, changes.Single().Value);
            Assert.AreEqual(new HotKeyChanged(model.UUID, HotKeyChangeKind.Updated), messages.Single());
            var persisted = JsonSerializer.Deserialize<KitopiaConfig>(File.ReadAllText(path), ConfigManger.DefaultOptions)!;
            Assert.AreEqual((ushort)2, persisted.selectionTranslationAutoHotKey.MouseButton);
            Assert.IsTrue(service.Modify(candidate), "Unchanged JSON is already persisted.");
            Assert.IsTrue(service.UnRegister(model.UUID));
            Assert.IsFalse(model.IsEnabled);
            Assert.IsFalse(service.IsActive(model.UUID));
            Assert.AreEqual(deferred, GetHotkey(model.UUID).IsDeferred);
            persisted = JsonSerializer.Deserialize<KitopiaConfig>(File.ReadAllText(path), ConfigManger.DefaultOptions)!;
            Assert.IsFalse(persisted.selectionTranslationAutoHotKey.IsEnabled);
        }
        finally
        {
            WeakReferenceMessenger.Default.UnregisterAll(messages);
            ConfigManger.RemoveConfig(key);
            File.Delete(path);
            File.Delete(path + ".bak");
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Editor_RejectedConfigWrite_ShowsSaveErrorAndKeepsDraftOpen() => RunAsync(service =>
    {
        var key = $"hotkey-{Guid.NewGuid():N}";
        var path = KitopiaPaths.GetConfigFilePath(key);
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IHotKetImpl>(service).BuildServiceProvider();
        try
        {
            ServiceManager.Services = services;
            File.WriteAllText(path, "broken");
            var config = (KitopiaConfig)ConfigManger.LoadConfig(key, new KitopiaConfig(), useDefaultsOnInvalidJson: true);
            var model = config.selectionTranslationAutoHotKey;
            Assert.IsTrue(service.Register(model, _ => { }));
            var editor = new HotKeyEditorWindow(model);
            try
            {
                editor.Show();
                editor.FindControl<NumericUpDown>("DragDistance")!.Value = 12;
                editor.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsTrue(editor.IsVisible);
                Assert.AreEqual(Lang.Get("lang.kitopia.messages.failed_to_save_the_configuration_recent_changes_may_not_be_written_check_the_logs"),
                    editor.FindControl<TextBlock>("ValidationMessage")!.Text);
                Assert.AreEqual((ushort)4, model.DragDistancePixels);
                Assert.IsTrue(service.IsActive(model.UUID));
            }
            finally { editor.Close(); }
        }
        finally
        {
            ServiceManager.Services = originalServices;
            ConfigManger.RemoveConfig(key);
            File.Delete(path);
            File.Delete(path + ".bak");
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Modify_InvalidCandidate_RestoresOriginalRegistration() => RunAsync(service =>
    {
        var model = new HotKeyModel { Type = HotKeyType.Mouse, MouseButton = 1, IsEnabled = true };
        service.Register(model, _ => { });
        var candidate = new HotKeyModel(model) { Type = HotKeyType.Keyboard, SelectKey = EKey.未设置 };
        Assert.IsFalse(service.Modify(candidate));
        Assert.AreSame(model, service.GetByUuid(model.UUID));
        Assert.AreEqual(HotKeyType.Mouse, model.Type);
        Assert.AreEqual((ushort)1, model.MouseButton);
        Assert.IsTrue(model.IsEnabled);
        Assert.AreEqual(0, GetHotkey(model.UUID).Id);
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task RegisterAndRemove_OpenPage_UpdatesExistingCollectionAndPreservesEnabledIntent() => RunAsync(service =>
    {
        var previousServices = ServiceManager.Services;
        using var provider = new ServiceCollection().AddSingleton<IHotKetImpl>(service).BuildServiceProvider();
        ServiceManager.Services = provider;
        var viewModel = new HotKeyManagerPageViewModel(service);
        var collection = viewModel.KeyModels;
        try
        {
            var model = new HotKeyModel { Type = HotKeyType.Mouse, MouseButton = 1, IsEnabled = true };
            Assert.IsTrue(service.Register(model, _ => { }));
            Assert.IsTrue(collection.Contains(model));
            Assert.AreSame(collection, viewModel.KeyModels);
            Assert.IsTrue(service.Remove(model.UUID));
            Assert.IsFalse(collection.Contains(model));
            Assert.IsTrue(model.IsEnabled);
        }
        finally
        {
            WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            ServiceManager.Services = previousServices;
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Register_DisallowedInFullScreen_UsesSharedHookAndPreservesSetting() => RunAsync(service =>
    {
        var model = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            SelectKey = EKey.K,
            ProcessScope = HotKeyProcessScope.All,
            IgnoreTextInput = false,
            AllowInFullScreen = false
        };
        Assert.IsTrue(service.Register(model, _ => { }));
        Assert.AreEqual(0, GetHotkey(model.UUID).Id);
        Assert.IsFalse(service.GetByUuid(model.UUID)!.AllowInFullScreen);

        var disabledCandidate = new HotKeyModel(model) { IsEnabled = false, AllowInFullScreen = true };
        Assert.IsTrue(service.Modify(disabledCandidate));
        Assert.IsTrue(service.GetByUuid(model.UUID)!.AllowInFullScreen);
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow(0, 0, 1920, 1080, 0, 0, 1920, 1080, true)]
    [DataRow(1920, 0, 3840, 1080, 1922, 1, 3839, 1079, true)]
    [DataRow(-8, -8, 1928, 1048, 0, 0, 1920, 1080, false)]
    [DataRow(-8, -8, 1928, 1088, 0, 0, 1920, 1080, false)]
    [DataRow(0, 0, 0, 0, 0, 0, 1920, 1080, false)]
    public void FullScreenDetector_EvaluatesMonitorBoundsAndShellWindows(
        int winLeft, int winTop, int winRight, int winBottom,
        int monLeft, int monTop, int monRight, int monBottom,
        bool expected)
    {
        var windowRect = new RECT(winLeft, winTop, winRight, winBottom);
        var monitorRect = new RECT(monLeft, monTop, monRight, monBottom);
        Assert.AreEqual(expected, WindowFullScreenDetector.IsWindowRectFullScreen(windowRect, monitorRect));
        Assert.IsTrue(WindowFullScreenDetector.IsDesktopShellClassName("Progman"));
        Assert.IsTrue(WindowFullScreenDetector.IsDesktopShellClassName("WorkerW"));
        Assert.IsFalse(WindowFullScreenDetector.IsDesktopShellClassName("CabinetWClass"));
        Assert.IsFalse(WindowFullScreenDetector.IsFullScreenWindow(HWND.NULL));
        Assert.IsFalse(WindowFullScreenDetector.IsFullScreenWindow(User32.GetShellWindow()));
        Assert.IsFalse(WindowFullScreenDetector.IsFullScreenWindow(User32.GetDesktopWindow()));
    }

    [TestMethod]
    public Task Editor_AllowInFullScreen_TogglesAndSavesPerHotkeyWithoutMutatingOtherHotkeys() => RunAsync(_ =>
    {
        var recorder = new RecordingHotkeys();
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IHotKetImpl>(recorder).BuildServiceProvider();
        var model = new HotKeyModel { IsEnabled = false, SelectKey = EKey.K, AllowInFullScreen = true };
        var siblingModel = new HotKeyModel { IsEnabled = true, SelectKey = EKey.Q, AllowInFullScreen = true };
        var window = new HotKeyEditorWindow(model);
        try
        {
            ServiceManager.Services = services;
            window.Show();
            var toggle = window.FindControl<ToggleSwitch>("AllowInFullScreen")!;
            var ignoreTextToggle = window.FindControl<ToggleSwitch>("IgnoreTextInput")!;
            Assert.IsTrue(toggle.IsChecked == true);
            Assert.IsFalse(ignoreTextToggle.IsChecked == true);
            toggle.IsChecked = false;
            ignoreTextToggle.IsChecked = true;
            window.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsNotNull(recorder.Modified);
            Assert.IsFalse(recorder.Modified.AllowInFullScreen);
            Assert.IsTrue(recorder.Modified.IgnoreTextInput);
            Assert.IsTrue(model.AllowInFullScreen, "Original model must remain unchanged when Modify does not commit it.");
            Assert.IsTrue(siblingModel.AllowInFullScreen);
        }
        finally
        {
            window.Close();
            ServiceManager.Services = originalServices;
        }

        var pausedWindow = new HotKeyEditorWindow(new HotKeyModel { SelectKey = EKey.K, AllowInFullScreen = false });
        try
        {
            pausedWindow.Show();
            Assert.IsFalse(pausedWindow.FindControl<ToggleSwitch>("AllowInFullScreen")!.IsChecked == true);
        }
        finally
        {
            pausedWindow.Close();
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task CompactControl_PausedInFullScreen_DisplaysSuffixInScopeDescription() => RunAsync(_ =>
    {
        var model = new HotKeyModel
        {
            IsEnabled = true,
            SelectKey = EKey.K,
            AllowInFullScreen = false
        };
        var control = new HotKeyShow { HotKeyModel = model };
        StringAssert.Contains(control.ScopeDescription, Kitopia.Feature.Localization.Lang.Get("lang.kitopia.hotkeys.fullscreen_paused_suffix").TrimStart(' ', '·'));
        model.AllowInFullScreen = true;
        Assert.AreEqual(Kitopia.Feature.Localization.Lang.Get("lang.kitopia.all_processes"), control.ScopeDescription);
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Modify_ScenarioStateLocked_RollsBackAndCanRetry() => RunAsync(service =>
    {
        using var scenario = new Kitopia.Desktop.Features.CustomScenario.CustomScenario();
        var model = scenario.RunHotKey = new HotKeyModel { Type = HotKeyType.Mouse, MouseButton = 1, IsEnabled = true };
        var scenarios = Kitopia.Desktop.Features.CustomScenario.CustomScenarioManger.CustomScenarios;
        var path = Path.Combine(KitopiaPaths.GetScenarioDataDirectory(Guid.Parse(scenario.Uuid)), "local.json");
        scenario.CommitTriggers(DateTimeOffset.UtcNow);
        scenarios.Add(scenario);
        try
        {
            scenario.PersistLocalState();
            var before = File.ReadAllBytes(path);
            Assert.IsTrue(service.Register(model, _ => { }));
            var edit = new HotKeyModel(model) { MouseButton = 2 };
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.AreEqual(HotKeyEditResult.SaveFailed, service.ModifyWithResult(edit));
                Assert.AreEqual(HotKeyEditResult.SaveFailed, service.UnRegisterWithResult(model.UUID));
            }
            Assert.AreEqual((ushort)1, model.MouseButton);
            Assert.IsTrue(service.IsActive(model.UUID));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
            Assert.AreEqual(HotKeyEditResult.Success, service.ModifyWithResult(edit));
            using var saved = JsonDocument.Parse(File.ReadAllBytes(path));
            Assert.AreEqual(2, saved.RootElement.GetProperty("RunHotKey").GetProperty("MouseButton").GetInt32());
        }
        finally
        {
            scenarios.Remove(scenario);
            scenario.DeleteLocalState();
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Modify_UninitializedScenario_DoesNotBreakNotification() => RunAsync(service =>
    {
        using var scenario = new Kitopia.Desktop.Features.CustomScenario.CustomScenario();
        var model = new HotKeyModel { Type = HotKeyType.Mouse, MouseButton = 1, IsEnabled = true };
        service.Register(model, _ => { });
        Assert.IsTrue(service.Modify(new HotKeyModel(model) { MouseButton = 2 }));
        return Task.CompletedTask;
    });

    private static void RaiseMouseEvent(HookMouseButton button, bool pressed, short x = 0, short y = 0) => typeof(HotKeyImpl)
        .GetMethod(pressed ? "OnMousePressed" : "OnMouseReleased", BindingFlags.Static | BindingFlags.NonPublic)!
        .Invoke(null, [null, new MouseHookEventArgs(new UioHookEvent { Mouse = new MouseEventData { Button = button, X = x, Y = y } })]);

    private static async Task RunAsync(Func<HotKeyImpl, Task> test)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var originalConfigs = ConfigManger.Configs;
            ConfigManger.Configs = new Dictionary<string, ConfigBase>();
            var service = new HotKeyImpl();
            var registered = service.GetAllRegistered().Select(model => model.UUID).ToHashSet();
            try
            {
                await test(service);
            }
            finally
            {
                ConfigManger.Configs.Clear();
                foreach (var model in service.GetAllRegistered())
                    if (!registered.Contains(model.UUID)) service.Remove(model.UUID);
                ConfigManger.Configs = originalConfigs;
            }
            return true;
        });
    }

    private sealed class RecordingConfigService : IConfigService
    {
        public string? SavedKey { get; private set; }

        public void Save(string key) => SavedKey = key;
    }

    private class TranslationWindowToolProxy : DispatchProxy
    {
        public int CallCount { get; private set; }
        public nint LastHandle { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Assert.IsNotNull(targetMethod);
            Assert.AreEqual(nameof(IWindowTool.SetWindowTopMost), targetMethod.Name);
            Assert.IsNotNull(args);
            Assert.HasCount(3, args);
            var handle = args[0];
            var topMost = args[1];
            var showOverlay = args[2];
            Assert.IsNotNull(handle);
            Assert.IsNotNull(topMost);
            Assert.IsNotNull(showOverlay);
            LastHandle = (nint)handle;
            Assert.IsTrue((bool)topMost);
            Assert.IsFalse((bool)showOverlay, "Selection translation must not create interactive topmost overlays.");
            CallCount++;
            return null;
        }
    }

    private sealed class SelectionTranslationBackend : ITextSelectionService, ISelectionTextTranslator
    {
        public Func<CancellationToken, Task<string>> Translate { get; init; } = _ => Task.FromResult("translated text");
        public nint SourceWindow { get; set; }
        public int TranslationCount { get; private set; }
        public bool ClipboardFallbackAllowed { get; private set; }

        public Task<TextSelectionSnapshot?> TryGetSelectionAsync(bool allowClipboardFallback,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ClipboardFallbackAllowed |= allowClipboardFallback;
            var sourceWindow = SourceWindow != 0 ? SourceWindow : (nint)User32.GetForegroundWindow();
            return Task.FromResult<TextSelectionSnapshot?>(new TextSelectionSnapshot(
                "selected text", sourceWindow, "selection-test", null));
        }

        public Task<string> TranslateSelectionAsync(string text,
            TranslationSourceLanguage sourceLanguage = TranslationSourceLanguage.Auto,
            TranslationTargetLanguage targetLanguage = TranslationTargetLanguage.SimplifiedChinese,
            CancellationToken cancellationToken = default)
        {
            TranslationCount++;
            return Translate(cancellationToken);
        }
    }

    private sealed class RecordingHotkeys : IHotKetImpl
    {
        public HotKeyModel? Existing { get; init; }
        public string? RequestedUuid { get; private set; }
        public string? RequestedMessage { get; private set; }
        public bool RequestedEnableOnSave { get; private set; }
        public HotKeyModel? Modified { get; private set; }
        public int ModifyCallCount { get; private set; }
        public bool ModifyResult { get; init; } = true;
        public bool Modify(HotKeyModel model) { ModifyCallCount++; Modified = model; if (ModifyResult) Existing?.ApplySettings(model); return ModifyResult; }
        public void Init() => throw new NotSupportedException();
        public void StartHook() => throw new NotSupportedException();
        public bool Register(HotKeyModel model, Action<HotKeyModel> callback, bool initHotKey = true) => throw new NotSupportedException();
        public bool UnRegister(string uuid) => throw new NotSupportedException();
        public bool Remove(string uuid) => throw new NotSupportedException();
        public bool RequestUserModify(string uuid) => RequestUserModify(uuid, null, false);
        public bool RequestUserModify(string uuid, string? initialValidationMessage, bool enableOnSave = false)
        {
            RequestedUuid = uuid;
            RequestedMessage = initialValidationMessage;
            RequestedEnableOnSave = enableOnSave;
            return true;
        }
        public HotKeyModel? GetByUuid(string uuid) => Existing;
        public bool IsActive(string uuid) => Existing?.UUID == uuid && Existing.IsEnabled;
        public IEnumerable<HotKeyModel> GetAllRegistered() => throw new NotSupportedException();
    }

    [TestMethod]
    public void FormatWindow_ZeroHandle_ReturnsNullString()
    {
        Assert.AreEqual("null", SelectionTranslationService.FormatWindow(0));
    }

    [TestMethod]
    public Task Register_DuplicateChord_PreservesEnabledIntentAndTracksConflictReason() => RunAsync(service =>
    {
        var primary = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            IsSelectCtrl = true,
            IsSelectAlt = true,
            SelectKey = EKey.Q,
            ProcessScope = HotKeyProcessScope.All
        };
        var duplicate = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            IsSelectCtrl = true,
            IsSelectAlt = true,
            SelectKey = EKey.Q,
            ProcessScope = HotKeyProcessScope.All,
            IgnoreTextInput = true
        };
        // First hotkey uses hook registration (no Win32 handle conflict) so second hits DuplicateInApp deterministically.
        primary.IgnoreTextInput = true;
        Assert.IsTrue(service.Register(primary, _ => { }));
        Assert.IsFalse(service.Register(duplicate, _ => { }));

        Assert.IsTrue(duplicate.IsEnabled);
        Assert.IsFalse(service.IsActive(duplicate.UUID));
        Assert.IsTrue(service.HasConflict(duplicate.UUID));
        var status = service.GetStatus(duplicate.UUID);
        Assert.AreEqual(HotKeyRegistrationState.Conflict, status.State);
        Assert.AreEqual(HotKeyFailureReason.DuplicateInApp, status.FailureReason);
        Assert.AreEqual(primary.UUID, status.ConflictingUuid);
        Assert.IsTrue(service.GetAttentionHotKeys().Any(model => model.UUID == duplicate.UUID));

        // Disabling the primary frees the chord; Retry activates duplicate without touching IsEnabled.
        Assert.IsTrue(service.UnRegister(primary.UUID));
        Assert.IsFalse(primary.IsEnabled);
        Assert.AreEqual(HotKeyRegistrationState.Disabled, service.GetStatus(primary.UUID).State);

        var messages = new List<HotKeyChanged>();
        WeakReferenceMessenger.Default.Register<HotKeyChanged>(messages, static (recipient, message) =>
            ((List<HotKeyChanged>)recipient).Add(message));
        try
        {
            Assert.IsTrue(service.Retry(duplicate.UUID));
            Assert.IsTrue(duplicate.IsEnabled);
            Assert.IsTrue(service.IsActive(duplicate.UUID));
            Assert.AreEqual(HotKeyRegistrationState.Active, service.GetStatus(duplicate.UUID).State);
            Assert.IsTrue(messages.Any(m => m.Uuid == duplicate.UUID && m.Kind == HotKeyChangeKind.StatusChanged));
            Assert.IsFalse(messages.Any(m => m.Uuid == duplicate.UUID && m.Kind == HotKeyChangeKind.Updated));
        }
        finally { WeakReferenceMessenger.Default.UnregisterAll(messages); }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Register_EnabledUnsetAndInvalidMouse_DistinguishesUnsetFromFailed() => RunAsync(service =>
    {
        var unset = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            SelectKey = EKey.未设置
        };
        var invalidMouse = new HotKeyModel
        {
            Type = HotKeyType.Mouse,
            IsEnabled = true,
            MouseButton = (ushort)MouseHookType.MiddleButton,
            MouseTrigger = MouseHotKeyTrigger.DragRelease,
            DragDistancePixels = 0
        };

        Assert.IsFalse(service.Register(unset, _ => { }));
        Assert.IsTrue(unset.IsEnabled);
        Assert.IsFalse(service.HasConflict(unset.UUID));
        Assert.AreEqual(HotKeyRegistrationState.Unset, service.GetStatus(unset.UUID).State);

        Assert.IsFalse(service.Register(invalidMouse, _ => { }));
        Assert.IsTrue(invalidMouse.IsEnabled);
        Assert.IsFalse(service.HasConflict(invalidMouse.UUID));
        var failedStatus = service.GetStatus(invalidMouse.UUID);
        Assert.AreEqual(HotKeyRegistrationState.Failed, failedStatus.State);
        Assert.AreEqual(HotKeyFailureReason.InvalidConfig, failedStatus.FailureReason);

        var attentionUuids = service.GetAttentionHotKeys().Select(m => m.UUID).ToArray();
        CollectionAssert.DoesNotContain(attentionUuids, unset.UUID);
        CollectionAssert.Contains(attentionUuids, invalidMouse.UUID);
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task ActivateDeferred_Conflict_PreservesEnabledIntentAndEmitsStatusChanged() => RunAsync(service =>
    {
        var blocker = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            IsSelectCtrl = true,
            IsSelectShift = true,
            SelectKey = EKey.Y,
            ProcessScope = HotKeyProcessScope.All,
            IgnoreTextInput = true
        };
        var deferred = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            IsSelectCtrl = true,
            IsSelectShift = true,
            SelectKey = EKey.Y,
            ProcessScope = HotKeyProcessScope.All,
            IgnoreTextInput = true
        };

        Assert.IsTrue(service.Register(blocker, _ => { }));
        Assert.IsTrue(service.RegisterDeferred(deferred, _ => { }));
        Assert.AreEqual(HotKeyRegistrationState.Deferred, service.GetStatus(deferred.UUID).State);

        var messages = new List<HotKeyChanged>();
        WeakReferenceMessenger.Default.Register<HotKeyChanged>(messages, static (recipient, message) =>
            ((List<HotKeyChanged>)recipient).Add(message));
        try
        {
            var issues = service.ActivateDeferred();
            Assert.IsTrue(issues.Any(m => m.UUID == deferred.UUID));
            Assert.IsTrue(deferred.IsEnabled);
            Assert.IsFalse(service.IsActive(deferred.UUID));
            Assert.IsTrue(service.HasConflict(deferred.UUID));
            Assert.AreEqual(HotKeyFailureReason.DuplicateInApp, service.GetStatus(deferred.UUID).FailureReason);
            Assert.IsTrue(messages.Any(m => m.Uuid == deferred.UUID && m.Kind == HotKeyChangeKind.StatusChanged));
            Assert.IsFalse(messages.Any(m => m.Uuid == deferred.UUID && m.Kind == HotKeyChangeKind.Updated));
        }
        finally { WeakReferenceMessenger.Default.UnregisterAll(messages); }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task HotKeyShow_ConflictAndRetry_UpdatesBadgesAndDisableVisibility() => RunAsync(service =>
    {
        var blocker = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            IsSelectCtrl = true,
            IsSelectShift = true,
            SelectKey = EKey.P,
            ProcessScope = HotKeyProcessScope.All,
            IgnoreTextInput = true
        };
        var target = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            IsSelectCtrl = true,
            IsSelectShift = true,
            SelectKey = EKey.P,
            ProcessScope = HotKeyProcessScope.All,
            IgnoreTextInput = true
        };

        Assert.IsTrue(service.Register(blocker, _ => { }));
        Assert.IsFalse(service.Register(target, _ => { }));

        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IHotKetImpl>(service).BuildServiceProvider();
        ServiceManager.Services = services;
        var control = new HotKeyShow { HotKeyModel = target };
        var window = new Window { Content = control, Width = 540, Height = 180 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(control.HasConflict);
            Assert.IsTrue(control.NeedsAttention);
            Assert.IsFalse(control.IsActivated);
            Assert.IsTrue(control.ShowDisableButton);
            Assert.IsFalse(control.ShowEnableButton);
            Assert.IsFalse(control.ShowDisabledBadge);

            Assert.IsTrue(service.UnRegister(blocker.UUID));
            Assert.IsTrue(service.Retry(target.UUID));
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(control.HasConflict);
            Assert.IsFalse(control.NeedsAttention);
            Assert.IsTrue(control.IsActivated);
            Assert.IsTrue(control.ShowDisableButton);
            Assert.IsFalse(control.ShowEnableButton);
        }
        finally
        {
            window.Close();
            ServiceManager.Services = originalServices;
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Modify_RestoreStatusChanges_EmitsStatusChangedOnlyWhenChanged() => RunAsync(service =>
    {
        var blocker = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            IsSelectCtrl = true,
            IsSelectShift = true,
            SelectKey = EKey.L,
            ProcessScope = HotKeyProcessScope.All,
            IgnoreTextInput = true
        };
        var target = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            IsSelectCtrl = true,
            IsSelectShift = true,
            SelectKey = EKey.L,
            ProcessScope = HotKeyProcessScope.All,
            IgnoreTextInput = true
        };

        Assert.IsTrue(service.Register(blocker, _ => { }));
        Assert.IsFalse(service.Register(target, _ => { }));
        var invalidCandidate = new HotKeyModel(target) { Type = HotKeyType.Keyboard, SelectKey = EKey.未设置 };

        var messages = new List<HotKeyChanged>();
        WeakReferenceMessenger.Default.Register<HotKeyChanged>(messages, static (recipient, message) =>
            ((List<HotKeyChanged>)recipient).Add(message));
        try
        {
            // Repeated failed edit while conflict status is unchanged must not emit redundant StatusChanged.
            Assert.IsFalse(service.Modify(invalidCandidate));
            Assert.IsFalse(messages.Any(m => m.Uuid == target.UUID && m.Kind == HotKeyChangeKind.StatusChanged));

            // Free blocker, then fail edit: restore succeeds and transitions Conflict -> Active, emitting StatusChanged.
            Assert.IsTrue(service.UnRegister(blocker.UUID));
            messages.Clear();
            Assert.IsFalse(service.Modify(invalidCandidate));
            Assert.AreEqual(HotKeyRegistrationState.Active, service.GetStatus(target.UUID).State);
            Assert.IsTrue(service.IsActive(target.UUID));
            Assert.AreEqual(1, messages.Count(m => m.Uuid == target.UUID && m.Kind == HotKeyChangeKind.StatusChanged));
        }
        finally { WeakReferenceMessenger.Default.UnregisterAll(messages); }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task Register_PreviouslyDeferredWithLiveRestore_DoesNotStayDeferred() => RunAsync(service =>
    {
        var config = new KitopiaConfig { hasCompletedFirstRunSetup = true };
        ConfigManger.Configs[config.Name] = config;
        var model = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            IsSelectCtrl = true,
            IsSelectAlt = true,
            SelectKey = EKey.M,
            ProcessScope = HotKeyProcessScope.All,
            IgnoreTextInput = true
        };

        Assert.IsTrue(service.RegisterDeferred(model, _ => { }));
        var invalidCandidate = new HotKeyModel(model) { SelectKey = EKey.未设置 };
        Assert.IsFalse(service.Register(invalidCandidate, _ => { }));

        var entry = GetHotkey(model.UUID);
        Assert.IsFalse(entry.IsDeferred);
        Assert.IsGreaterThanOrEqualTo(0, entry.Id);
        Assert.IsTrue(service.IsActive(model.UUID));
        return Task.CompletedTask;
    });

    [TestMethod]
    public void HotKeyDisplay_FailureReason_FormatsAllReasonsAndFallback()
    {
        var previousLanguage = Lang.Current.Language;
        try
        {
            Lang.Current.UseLanguage("en-US");
            var other = new HotKeyModel { UUID = "other-uuid", MainName = "Kitopia", Name = "searchHotKey" };
            var hotKeys = new RecordingHotkeys { Existing = other };

            StringAssert.Contains(
                HotKeyDisplay.FailureReason(new HotKeyStatus(HotKeyRegistrationState.Conflict, HotKeyFailureReason.DuplicateInApp, "other-uuid"), hotKeys, _ => "Search"),
                "Search");
            StringAssert.Contains(
                HotKeyDisplay.FailureReason(new HotKeyStatus(HotKeyRegistrationState.Conflict, HotKeyFailureReason.DuplicateInApp, "missing-uuid"), null),
                "missing-uuid");
            Assert.AreEqual(
                Lang.Get("lang.kitopia.hotkey_reason.occupied_by_system"),
                HotKeyDisplay.FailureReason(new HotKeyStatus(HotKeyRegistrationState.Conflict, HotKeyFailureReason.OccupiedBySystem)));
            Assert.AreEqual(
                Lang.Get("lang.kitopia.hotkey_reason.invalid_config"),
                HotKeyDisplay.FailureReason(new HotKeyStatus(HotKeyRegistrationState.Failed, HotKeyFailureReason.InvalidConfig)));
            Assert.AreEqual(
                Lang.Get("lang.kitopia.hotkey_reason.platform_unavailable"),
                HotKeyDisplay.FailureReason(new HotKeyStatus(HotKeyRegistrationState.Failed, HotKeyFailureReason.PlatformUnavailable)));
        }
        finally
        {
            Lang.Current.UseLanguage(previousLanguage);
        }
    }

    [TestMethod]
    public Task HotKeyShow_CommandsAndShowStatusBadges_UpdateStateAndSuppressDuplicates() => RunAsync(service =>
    {
        var blocker = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            IsSelectCtrl = true,
            IsSelectAlt = true,
            SelectKey = EKey.B,
            ProcessScope = HotKeyProcessScope.All,
            IgnoreTextInput = true
        };
        var target = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = true,
            IsSelectCtrl = true,
            IsSelectAlt = true,
            SelectKey = EKey.B,
            ProcessScope = HotKeyProcessScope.All,
            IgnoreTextInput = true
        };
        Assert.IsTrue(service.Register(blocker, _ => { }));
        Assert.IsFalse(service.Register(target, _ => { }));

        var toast = new RecordingToastService();
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection()
            .AddSingleton<IHotKetImpl>(service)
            .AddSingleton<PluginCore.Notifications.INotificationService>(toast)
            .BuildServiceProvider();
        ServiceManager.Services = services;
        var control = new HotKeyShow { HotKeyModel = target, ShowStatusBadges = false };
        var window = new Window { Content = control, Width = 540, Height = 180 };
        try
        {
            window.Show();
            control.ApplyTemplate();
            Dispatcher.UIThread.RunJobs();
            var conflictBadge = control.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ConflictBadge");
            Assert.IsTrue(control.HasConflict);
            Assert.IsFalse(conflictBadge.IsVisible);

            // Clicking Retry while blocked keeps IsEnabled, does not show a toast, and shows a Flyout with the failure reason.
            control.RetryHotKey.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(target.IsEnabled);
            Assert.IsFalse(service.IsActive(target.UUID));
            Assert.IsEmpty(toast.Requests);
            var retryButton = control.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RetryButton");
            var flyout = FlyoutBase.GetAttachedFlyout(retryButton) as Flyout ?? FlyoutBase.GetAttachedFlyout(control) as Flyout;
            Assert.IsNotNull(flyout);
            Assert.IsTrue(flyout.IsOpen);
            var flyoutText = ((TextBlock)flyout.Content!).Text;
            Assert.IsFalse(string.IsNullOrWhiteSpace(flyoutText));
            Assert.AreSame(control.FindResource("KitopiaErrorFlyoutPresenter"), flyout.FlyoutPresenterTheme);
            var retryPresenter = ((TextBlock)flyout.Content!).GetVisualAncestors().OfType<FlyoutPresenter>().Single();
            Assert.AreEqual(0, retryPresenter.MinWidth);
            Assert.AreEqual(0, retryPresenter.MinHeight);
            Assert.IsGreaterThan(0, retryPresenter.Bounds.Height);
            Assert.IsLessThan(72, retryPresenter.Bounds.Height);

            // Disabling closes the flyout.
            control.ToggleHotKey.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(flyout.IsOpen);
            Assert.IsFalse(target.IsEnabled);

            // Re-enable intent into conflict, verify Retry reopens flyout, then detaching hides it.
            target.IsEnabled = true;
            Assert.IsFalse(service.Retry(target.UUID));
            control.RetryHotKey.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(flyout.IsOpen);
            window.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(flyout.IsOpen);

            // Reattach, free blocker and click Retry: closes the Flyout and recovers to Active.
            window.Content = control;
            Assert.IsTrue(service.UnRegister(blocker.UUID));
            control.RetryHotKey.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(flyout.IsOpen);
            Assert.IsTrue(control.IsActivated);

            // Clicking Disable turns off IsEnabled intent.
            control.ToggleHotKey.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(target.IsEnabled);
            Assert.IsFalse(control.IsActivated);
            Assert.IsTrue(control.ShowEnableButton);
        }
        finally
        {
            window.Close();
            ServiceManager.Services = originalServices;
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task DesktopStartupRunner_PostStartupBurst_CoalescesIntoOneLocaleAwareToast() => RunAsync(service =>
    {
        var previousLanguage = Lang.Current.Language;
        var toast = new RecordingToastService();
        using var services = new ServiceCollection()
            .AddSingleton<IHotKetImpl>(service)
            .AddSingleton<PluginCore.Notifications.INotificationService>(toast)
            .BuildServiceProvider();
        var runner = new DesktopStartupRunner(services, Log.Logger, new DesktopLifetime(services));
        var completedField = typeof(DesktopStartupRunner).GetField("_startupHotKeySummaryCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!;
        completedField.SetValue(runner, 1);
        runner.RegisterHotKeyIssueListener();

        var first = new HotKeyModel { MainName = "Kitopia", Name = "First", Type = HotKeyType.Mouse, IsEnabled = true, MouseButton = 1, MouseTrigger = MouseHotKeyTrigger.DragRelease, DragDistancePixels = 0 };
        var second = new HotKeyModel { MainName = "Kitopia", Name = "Second", Type = HotKeyType.Mouse, IsEnabled = true, MouseButton = 2, MouseTrigger = MouseHotKeyTrigger.DragRelease, DragDistancePixels = 0 };
        try
        {
            Lang.Current.UseLanguage("en-US");
            Assert.IsFalse(service.Register(first, _ => { }));
            Assert.IsFalse(service.Register(second, _ => { }));
            Dispatcher.UIThread.RunJobs();

            Assert.HasCount(1, toast.Requests);
            var request = toast.Requests[0];
            StringAssert.Contains(request.Body, ", ");
            Assert.IsFalse(request.Body.Contains('、'));
            Assert.AreEqual(Lang.Get("lang.kitopia.onboarding.open_hotkey_manager"), request.Actions[0].Label);
            Assert.IsTrue(request.Actions[0].IsPrimary);
            Assert.AreEqual(Lang.Format("lang.kitopia.onboarding.hotkey_conflicts_summary_title_value", 2), request.Title);
        }
        finally
        {
            WeakReferenceMessenger.Default.UnregisterAll(runner);
            Lang.Current.UseLanguage(previousLanguage);
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public void NotificationMessage_GetActionableDuration_AppliesTieredPolicy()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(4),
            PluginCore.Notifications.NotificationMessage.GetActionableDuration(PluginCore.Notifications.NotificationSeverity.Info, true));
        Assert.AreEqual(TimeSpan.FromSeconds(4),
            PluginCore.Notifications.NotificationMessage.GetActionableDuration(PluginCore.Notifications.NotificationSeverity.Success, false));
        Assert.AreEqual(TimeSpan.FromSeconds(6),
            PluginCore.Notifications.NotificationMessage.GetActionableDuration(PluginCore.Notifications.NotificationSeverity.Warning, false));
        Assert.IsNull(
            PluginCore.Notifications.NotificationMessage.GetActionableDuration(PluginCore.Notifications.NotificationSeverity.Warning, true));
        Assert.AreEqual(TimeSpan.FromSeconds(6),
            PluginCore.Notifications.NotificationMessage.GetActionableDuration(PluginCore.Notifications.NotificationSeverity.Error, false));
        Assert.IsNull(
            PluginCore.Notifications.NotificationMessage.GetActionableDuration(PluginCore.Notifications.NotificationSeverity.Error, true));
    }

    [TestMethod]
    public Task HotKeyShow_ToggleEnableFailure_OpensEditorWithReasonWithoutGlobalToast() => RunAsync(_ =>
    {
        var model = new HotKeyModel
        {
            Type = HotKeyType.Keyboard,
            IsEnabled = false,
            IsSelectCtrl = true,
            SelectKey = EKey.K
        };
        var recorder = new RecordingHotkeys { Existing = model, ModifyResult = false };
        var toast = new RecordingToastService();
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection()
            .AddSingleton<IHotKetImpl>(recorder)
            .AddSingleton<PluginCore.Notifications.INotificationService>(toast)
            .BuildServiceProvider();
        try
        {
            ServiceManager.Services = services;
            var control = new HotKeyShow { HotKeyModel = model };
            control.ToggleHotKey.Execute(null);
            Assert.IsEmpty(toast.Requests);
            Assert.AreEqual(model.UUID, recorder.RequestedUuid);
            Assert.IsTrue(recorder.RequestedEnableOnSave);
            Assert.IsFalse(string.IsNullOrWhiteSpace(recorder.RequestedMessage));
        }
        finally { ServiceManager.Services = originalServices; }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task HotKeyEditorWindow_InitialValidationMessage_IsDisplayedInline() => RunAsync(_ =>
    {
        var model = new HotKeyModel { Type = HotKeyType.Keyboard, IsEnabled = false, SelectKey = EKey.K };
        var recorder = new RecordingHotkeys { Existing = model, ModifyResult = true };
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection()
            .AddSingleton<IHotKetImpl>(recorder)
            .BuildServiceProvider();
        ServiceManager.Services = services;
        var window = new HotKeyEditorWindow(model, "Conflict reason text", enableOnSave: true);
        try
        {
            window.Show();
            Assert.AreEqual("Conflict reason text", window.FindControl<TextBlock>("ValidationMessage")!.Text);
            var saveButton = window.FindControl<Button>("SaveButton")!;
            Assert.IsFalse((FlyoutBase.GetAttachedFlyout(saveButton) as Flyout)?.IsOpen == true);
            saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsNotNull(recorder.Modified);
            Assert.IsTrue(recorder.Modified.IsEnabled);
        }
        finally
        {
            window.Close();
            ServiceManager.Services = originalServices;
        }
        return Task.CompletedTask;
    });

    [TestMethod]
    public Task HotKeyEditorWindow_SaveFailure_ShowsFlyoutAnchoredToSaveButton() => RunAsync(_ =>
    {
        var model = new HotKeyModel { Type = HotKeyType.Keyboard, IsEnabled = true, SelectKey = EKey.K };
        var recorder = new RecordingHotkeys { Existing = model, ModifyResult = false };
        var originalServices = ServiceManager.Services;
        using var services = new ServiceCollection()
            .AddSingleton<IHotKetImpl>(recorder)
            .BuildServiceProvider();
        ServiceManager.Services = services;
        var window = new HotKeyEditorWindow(model);
        try
        {
            window.Show();
            var saveButton = window.FindControl<Button>("SaveButton")!;
            saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var flyout = FlyoutBase.GetAttachedFlyout(saveButton) as Flyout;
            Assert.IsNotNull(flyout);
            Assert.IsTrue(flyout.IsOpen);
            Assert.AreEqual(PlacementMode.TopEdgeAlignedRight, flyout.Placement);
            var contentBlock = (TextBlock)flyout.Content!;
            Assert.AreEqual(280, contentBlock.MaxWidth);
            Assert.AreEqual(Avalonia.Media.TextWrapping.Wrap, contentBlock.TextWrapping);
            Assert.AreSame(window.FindResource("KitopiaErrorFlyoutPresenter"), flyout.FlyoutPresenterTheme);
            var presenter = contentBlock.GetVisualAncestors().OfType<FlyoutPresenter>().Single();
            Assert.AreEqual(0, presenter.MinWidth);
            Assert.AreEqual(0, presenter.MinHeight);
            Assert.IsGreaterThan(0, presenter.Bounds.Height);
            Assert.IsLessThan(72, presenter.Bounds.Height);
            var flyoutText = contentBlock.Text;
            Assert.IsFalse(string.IsNullOrWhiteSpace(flyoutText));
            Assert.AreEqual(flyoutText, window.FindControl<TextBlock>("ValidationMessage")!.Text);
            Assert.AreEqual(1, recorder.ModifyCallCount);

            // Missing process names for a scoped hotkey also opens the Flyout without calling Modify.
            flyout.Hide();
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(flyout.IsOpen);
            window.FindControl<ComboBox>("ProcessScope")!.SelectedIndex = 1;
            saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(flyout.IsOpen);
            var expectedMissingProcess = Lang.Get("lang.kitopia.enter_at_least_one_process_name");
            var missingProcessText = ((TextBlock)flyout.Content!).Text;
            Assert.AreEqual(expectedMissingProcess, missingProcessText);
            Assert.AreNotEqual(flyoutText, missingProcessText);
            Assert.AreEqual(expectedMissingProcess, window.FindControl<TextBlock>("ValidationMessage")!.Text);
            Assert.AreEqual(1, recorder.ModifyCallCount);

            // Unwrapped TextBlock content also wraps within KitopiaErrorFlyoutPresenter without clipping.
            var unwrappedBlock = new TextBlock { Text = new string('W', 120) };
            var unwrappedFlyout = new Flyout
            {
                Content = unwrappedBlock,
                FlyoutPresenterTheme = (Avalonia.Styling.ControlTheme)window.FindResource("KitopiaErrorFlyoutPresenter")!
            };
            FlyoutBase.SetAttachedFlyout(window, unwrappedFlyout);
            unwrappedFlyout.ShowAt(window);
            Dispatcher.UIThread.RunJobs();
            var unwrappedPresenter = unwrappedBlock.GetVisualAncestors().OfType<FlyoutPresenter>().Single();
            Assert.AreEqual(Avalonia.Media.TextWrapping.Wrap, unwrappedBlock.TextWrapping);
            Assert.IsLessThanOrEqualTo(360, unwrappedPresenter.Bounds.Width);
            Assert.IsGreaterThan(52, unwrappedPresenter.Bounds.Height);
            unwrappedFlyout.Hide();
            Dispatcher.UIThread.RunJobs();

            // Plain string content also wraps within KitopiaErrorFlyoutPresenter without clipping.
            var plainFlyout = new Flyout
            {
                Content = new string('W', 120),
                FlyoutPresenterTheme = (Avalonia.Styling.ControlTheme)window.FindResource("KitopiaErrorFlyoutPresenter")!
            };
            FlyoutBase.SetAttachedFlyout(window, plainFlyout);
            plainFlyout.ShowAt(window);
            Dispatcher.UIThread.RunJobs();
            var plainPresenter = (FlyoutPresenter)plainFlyout.Popup.Child!;
            var plainTextBlock = plainPresenter.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.AreEqual(Avalonia.Media.TextWrapping.Wrap, plainTextBlock.TextWrapping);
            Assert.IsLessThanOrEqualTo(360, plainPresenter.Bounds.Width);
            Assert.IsGreaterThan(52, plainPresenter.Bounds.Height);
            plainFlyout.Hide();
            Dispatcher.UIThread.RunJobs();

            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(flyout.IsOpen);

            // Unset hotkey also shows the Flyout on Save without calling Modify.
            var unsetWindow = new HotKeyEditorWindow(new HotKeyModel { Type = HotKeyType.Keyboard, SelectKey = EKey.未设置 });
            try
            {
                unsetWindow.Show();
                var unsetSave = unsetWindow.FindControl<Button>("SaveButton")!;
                unsetSave.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                var unsetFlyout = FlyoutBase.GetAttachedFlyout(unsetSave) as Flyout;
                Assert.IsNotNull(unsetFlyout);
                Assert.IsTrue(unsetFlyout.IsOpen);
                var expectedUnset = Lang.Get("lang.kitopia.enter_a_hotkey_first");
                var unsetText = ((TextBlock)unsetFlyout.Content!).Text;
                Assert.IsFalse(string.IsNullOrWhiteSpace(unsetText));
                Assert.AreEqual(expectedUnset, unsetText);
                Assert.AreEqual(expectedUnset, unsetWindow.FindControl<TextBlock>("ValidationMessage")!.Text);
                Assert.AreEqual(1, recorder.ModifyCallCount);
                unsetWindow.Close();
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(unsetFlyout.IsOpen);
            }
            finally { if (unsetWindow.IsVisible) unsetWindow.Close(); }
        }
        finally
        {
            if (window.IsVisible) window.Close();
            ServiceManager.Services = originalServices;
        }
        return Task.CompletedTask;
    });

    private sealed class RecordingToastService : PluginCore.Notifications.INotificationService
    {
        public List<PluginCore.Notifications.NotificationMessage> Requests { get; } = new();
        public Task NotifyAsync(string title, string body,
            PluginCore.Notifications.NotificationSeverity severity = PluginCore.Notifications.NotificationSeverity.Info) => Task.CompletedTask;
        public Task NotifyAsync(PluginCore.Notifications.NotificationMessage message)
        {
            Requests.Add(message);
            return Task.CompletedTask;
        }
        public PluginCore.Notifications.INotificationProgress StartProgress(string title, string body,
            PluginCore.Notifications.NotificationSeverity severity = PluginCore.Notifications.NotificationSeverity.Info,
            double initialPercent = 0, bool isIndeterminate = false) => throw new NotSupportedException();
    }
}
