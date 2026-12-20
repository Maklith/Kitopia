using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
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
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Abstractions.TextSelection;
using Kitopia.Desktop.Services;
using Kitopia.Desktop.ViewModels;
using Kitopia.Desktop.Windows;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;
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
        var config = new KitopiaConfig();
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
            var window = new SelectionTranslationWindow(new SelectionTranslationWindowViewModel(null!), new WindowToolServiceWindow());
            var translation = new SelectionTranslationService(hook, service, null!, null!, window);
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
            window.Close();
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
        var window = new SelectionTranslationWindow(new SelectionTranslationWindowViewModel(null!), new WindowToolServiceWindow());
        var service = new SelectionTranslationService(hook, hotkeys, backend, backend, window)
        {
            GetForegroundWindow = () => foreground
        };
        service.Start();
        try
        {
            await service.TriggerAutomaticAsync(config.selectionTranslationAutoHotKey).WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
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
            window.Close();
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
        var service = new SelectionTranslationService(hook, hotkeys, backend, backend, window)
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
            using var frame = window.CaptureRenderedFrame();
            frame?.Save(Path.Combine(Path.GetTempPath(), $"kitopia-selection-long-{maximumHeight}.png"));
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
        var service = new SelectionTranslationService(hook, hotkeys, backend, backend, window)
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
        var service = new SelectionTranslationService(hook, hotkeys, backend, backend, window)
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
            new SearchWindowService().ShowExplorerSearch(new HotKeyModel
            {
                SelectKey = EKey.任意键, TriggerText = "A"
            });
            CollectionAssert.AreEqual(new[] { "A" }, simulator.SimulatedText.ToArray());
            new SearchWindowService().ShowExplorerSearch(new HotKeyModel { SelectKey = EKey.K });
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

            using (var frame = window.CaptureRenderedFrame())
                frame?.Save(Path.Combine(Path.GetTempPath(), $"kitopia-mouse-hotkey-warning-{editor}.png"));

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
            using (var frame = buttonHost.CaptureRenderedFrame())
                frame?.Save(Path.Combine(Path.GetTempPath(), $"kitopia-mouse-hotkey-enable-{editor}.png"));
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
            StringAssert.Contains(control.ScopeDescription, "已停用");
            control.ToggleHotKey.Execute(null);
            Assert.IsTrue(model.IsEnabled);
            Assert.AreNotSame(model, recorder.Modified);
            Assert.AreEqual(model.UUID, recorder.Modified!.UUID);
            Assert.IsFalse(control.ScopeDescription.Contains("已停用"));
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
        var viewModel = new HotKeyManagerPageViewModel();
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
            Assert.AreEqual(nameof(IWindowTool.SetWindowTopMost), targetMethod!.Name);
            Assert.HasCount(3, args!);
            LastHandle = (nint)args[0]!;
            Assert.IsTrue((bool)args[1]!);
            Assert.IsFalse((bool)args[2]!, "Selection translation must not create interactive topmost overlays.");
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
        public HotKeyModel? Modified { get; private set; }
        public bool Modify(HotKeyModel model) { Modified = model; Existing?.ApplySettings(model); return true; }
        public void Init() => throw new NotSupportedException();
        public void StartHook() => throw new NotSupportedException();
        public bool Register(HotKeyModel model, Action<HotKeyModel> callback, bool initHotKey = true) => throw new NotSupportedException();
        public bool UnRegister(string uuid) => throw new NotSupportedException();
        public bool Remove(string uuid) => throw new NotSupportedException();
        public bool RequestUserModify(string uuid) { RequestedUuid = uuid; return true; }
        public HotKeyModel? GetByUuid(string uuid) => Existing;
        public bool IsActive(string uuid) => throw new NotSupportedException();
        public IEnumerable<HotKeyModel> GetAllRegistered() => throw new NotSupportedException();
    }

    [TestMethod]
    public void FormatWindow_ZeroHandle_ReturnsNullString()
    {
        Assert.AreEqual("null", SelectionTranslationService.FormatWindow(0));
    }
}
