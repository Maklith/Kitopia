using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Services;
using Kitopia.Feature.Avalonia;
using Kitopia.Feature.Localization;
using PluginCore.Notifications;

namespace KitopiaTest;

[TestClass]
[DoNotParallelize]
public sealed class NotificationInboxTests
{
    [TestMethod]
    [DataRow(0, 0, 1920, 1040, 600, 1060, 1.0, 425, 597, 350, 433)]
    [DataRow(0, 0, 1920, 1000, 504, 1030, 1.5, 242, 335, 525, 650)]
    [DataRow(0, 0, 1920, 1040, 10, 1060, 1.0, 10, 597, 350, 433)]
    [DataRow(0, 0, 1920, 1040, 1910, 1060, 1.0, 1560, 597, 350, 433)]
    [DataRow(-1920, -100, 1920, 1000, -1910, 930, 1.25, -1907, 345, 438, 542)]
    [DataRow(0, 40, 1920, 1040, 600, 20, 1.0, 425, 50, 350, 433)]
    [DataRow(0, 0, 800, 600, 400, 620, 2.0, 50, 20, 700, 560)]
    public void GetPopupBounds_TrayClick_AnchorsWithinWorkArea(
        int areaX, int areaY, int areaWidth, int areaHeight, int anchorX, int anchorY, double scaling,
        int expectedX, int expectedY, int expectedWidth, int expectedHeight)
    {
        var method = typeof(NotificationInboxWindow).GetMethod("GetPopupBounds", BindingFlags.Static | BindingFlags.NonPublic)!;
        var placement = (PixelRect)method.Invoke(null,
            [new PixelPoint(anchorX, anchorY), new PixelRect(areaX, areaY, areaWidth, areaHeight), scaling, new Size(350, 433)])!;
        Assert.AreEqual(new PixelRect(expectedX, expectedY, expectedWidth, expectedHeight), placement);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClearAll_Clicked_ClearsNotificationsAndCanReceiveNewOnes(bool dark)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var service = new DesktopNotificationService();
            try
            {
                var opened = false;
                var first = Suppress(service, new NotificationMessage
                {
                    Title = "新消息", Body = "设备发来了一条消息", OnClick = () => opened = true
                });
                var second = Suppress(service, new NotificationMessage
                {
                    Title = "文件传输完成", Body = "来自另一台设备的文件已接收"
                });
                Assert.IsTrue(service.ToggleInboxWindow());
                var window = GetField<NotificationInboxWindow>(service, "_inboxWindow");
                window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Assert.AreEqual(WindowDecorations.None, window.WindowDecorations);
                Assert.IsFalse(window.IsTitleBarVisible);
                Assert.IsFalse(window.IsMinimizeButtonVisible);
                Assert.IsFalse(window.IsRestoreButtonVisible);
                Assert.IsFalse(window.IsCloseButtonVisible);

                var button = window.FindControl<Button>("ClearAllButton")!;
                var items = window.FindControl<ItemsControl>("NotificationItemsControl")!;
                var rootGrid = (Grid)window.FindControl<Border>("NotificationInboxRoot")!.Child!;
                Assert.AreEqual(2, items.ItemCount);
                Assert.IsTrue(button.IsEffectivelyEnabled);
                var header = ((Grid)button.Parent!).Children.OfType<TextBlock>().Single();
                var buttonPosition = button.TranslatePoint(default, window)!.Value;
                var headerPosition = header.TranslatePoint(default, window)!.Value;
                Assert.IsTrue(headerPosition.X + header.Bounds.Width <= buttonPosition.X);
                Assert.IsTrue(buttonPosition.X + button.Bounds.Width <= window.Bounds.Width);
                using (var frame = window.CaptureRenderedFrame())
                {
                    Assert.IsNotNull(frame);
                }

                var clickPoint = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseDown(clickPoint, MouseButton.Left);
                window.MouseUp(clickPoint, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, items.ItemCount);
                Assert.IsFalse(button.IsEffectivelyEnabled);
                Assert.IsFalse(service.HasUnread);
                Assert.IsTrue(first.IsCompletedSuccessfully);
                Assert.IsTrue(second.IsCompletedSuccessfully);
                Assert.IsFalse(opened);
                Assert.IsTrue(rootGrid.Children.OfType<TextBlock>().Single(item => Grid.GetRow(item) == 1).IsVisible);

                var next = Suppress(service, new NotificationMessage { Title = "新消息", Body = "下一条消息" });
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, items.ItemCount);
                Assert.IsTrue(button.IsEffectivelyEnabled);
                Assert.IsTrue(service.HasUnread);
                service.ClearUnread();
                Assert.IsTrue(next.IsCompletedSuccessfully);
            }
            finally
            {
                service.Shutdown();
            }

            return true;
        });
    }

    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(false, 2)]
    [DataRow(true, 1)]
    [DataRow(true, 2)]
    public async Task Suppress_ServiceConstructedOnAnyThread_BlinksTrayAndClearRestoresNormalIcon(bool backgroundThread, int phaseCount)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var service = backgroundThread ? await Task.Run(() => new DesktopNotificationService()) : new DesktopNotificationService();
            try
            {
                var timer = GetField<DispatcherTimer>(service, "_trayBlinkTimer");
                Assert.AreSame(Dispatcher.UIThread, timer.Dispatcher, "Tray blinking must run on the UI dispatcher even when the service is created during background startup.");
                Assert.IsTrue(AssetLoader.Exists(new Uri("avares://Kitopia.Desktop/Assets/icon_notify.ico")));
                var trayIcon = TrayIcon.GetIcons(Application.Current!)![0];
                var completion = Suppress(service, new NotificationMessage { Title = "New message", Body = "Preview" });
                var notifyIcon = trayIcon.Icon;
                Assert.IsNotNull(notifyIcon);
                var ticks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var tickCount = 0;
                WindowIcon? dimIcon = notifyIcon;
                timer.Tick += (_, _) =>
                {
                    if (++tickCount == 1)
                    {
                        dimIcon = trayIcon.Icon;
                    }
                    if (tickCount == phaseCount)
                    {
                        ticks.TrySetResult();
                    }
                };
                await ticks.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsNotNull(dimIcon);
                Assert.AreNotSame(notifyIcon, dimIcon);
                if (phaseCount == 2)
                {
                    Assert.AreSame(notifyIcon, trayIcon.Icon);
                }
                StringAssert.Contains(trayIcon.ToolTipText!, "(1)");

                service.ClearUnread();
                Assert.IsFalse(timer.IsEnabled);
                Assert.IsNotNull(trayIcon.Icon);
                Assert.AreNotSame(notifyIcon, trayIcon.Icon);
                Assert.IsTrue(trayIcon.IsVisible);
                Assert.AreEqual("Kitopia.Desktop", trayIcon.ToolTipText);
                Assert.IsTrue(completion.IsCompletedSuccessfully);
            }
            finally
            {
                service.Shutdown();
            }

            return true;
        });
    }

    [TestMethod]
    [DataRow(16)]
    [DataRow(24)]
    [DataRow(32)]
    public async Task EmptyTrayIcon_LoadedOnWindows_IsIconWithTransparentPixels(int size)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Native tray icon validation requires Windows.");
        }

        await HeadlessTest.RunAsync(() =>
        {
            using var stream = AssetLoader.Open(new Uri("avares://Kitopia.Desktop/Assets/icon_empty.ico"));
            using var icon = new System.Drawing.Icon(stream, size, size);
            using var info = new Vanara.PInvoke.User32.ICONINFO();
            Assert.IsTrue(Vanara.PInvoke.User32.GetIconInfo((Vanara.PInvoke.HICON)icon.Handle, info));
            Assert.IsTrue(info.fIcon, "The empty tray frame must be an icon, not a cursor.");
            using var bitmap = icon.ToBitmap();
            Assert.AreEqual(size, bitmap.Width);
            Assert.AreEqual(size, bitmap.Height);
            for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                Assert.AreEqual(0, bitmap.GetPixel(x, y).A, $"Nontransparent pixel at ({x}, {y}).");
            }
        });
    }

    [TestMethod]
    public async Task Suppress_InboxOpenAtCapacity_UpdatesListAndUnreadCount()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var service = new DesktopNotificationService();
            try
            {
                var oldest = Suppress(service, new NotificationMessage { Title = "Oldest", Body = "Old preview" });
                Assert.IsTrue(service.ToggleInboxWindow());
                for (var i = 1; i <= 20; i++)
                {
                    Suppress(service, new NotificationMessage { Title = $"Message {i}", Body = $"Preview {i}" });
                }

                Dispatcher.UIThread.RunJobs();
                var window = GetField<NotificationInboxWindow>(service, "_inboxWindow");
                var items = window.FindControl<ItemsControl>("NotificationItemsControl")!;
                Assert.AreEqual(20, items.ItemCount);
                var headers = window.GetVisualDescendants().OfType<TextBlock>().Select(item => item.Text).ToArray();
                CollectionAssert.Contains(headers, "Message 20");
                CollectionAssert.DoesNotContain(headers, "Oldest");
                Assert.IsTrue(oldest.IsCompletedSuccessfully);
                Assert.AreEqual(20, GetField<IDictionary>(service, "_items").Count);
                StringAssert.Contains(TrayIcon.GetIcons(Application.Current!)![0].ToolTipText!, "(20)");
            }
            finally
            {
                service.Shutdown();
            }

            return true;
        });
    }

    [TestMethod]
    [DataRow(NotificationSeverity.Info, "Information", false, "zh-CN", 350)]
    [DataRow(NotificationSeverity.Success, "Success", true, "zh-CN", 280)]
    [DataRow(NotificationSeverity.Warning, "Warning", false, "en-US", 280)]
    [DataRow(NotificationSeverity.Error, "Error", true, "en-US", 350)]
    public async Task SuppressedCard_SeverityProgressAndActions_MatchNormalNotification(
        NotificationSeverity severity, string resourceKey, bool dark, string language, int width)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var originalLanguage = Lang.Current.Language;
            Lang.Current.UseLanguage(language);
            Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var normal = new DesktopNotificationService();
            var suppressed = new DesktopNotificationService();
            try
            {
                var message = new NotificationMessage
                {
                    Title = "Phone", Body = "project-archive-with-a-very-long-file-name.zip (10 MB)",
                    Severity = severity, Duration = null,
                    Actions =
                    [
                        new NotificationAction { Label = Lang.Get("lang.kitopia.agree"), IsPrimary = true },
                        new NotificationAction { Label = Lang.Get("lang.kitopia.reject") },
                        new NotificationAction { Label = Lang.Get("lang.kitopia.open_chat") }
                    ]
                };
                var add = typeof(DesktopNotificationService).GetMethod("AddOnUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!;
                add.Invoke(normal, [message, false, true, 45d, false]);
                add.Invoke(suppressed, [message, true, true, 45d, false]);
                Assert.IsTrue(suppressed.ToggleInboxWindow());
                var normalWindow = GetField<DesktopNotificationWindow>(normal, "_notificationWindow");
                var inboxWindow = GetField<NotificationInboxWindow>(suppressed, "_inboxWindow");
                inboxWindow.Width = width;
                await Task.Delay(350);
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var normalCard = normalWindow.GetVisualDescendants().OfType<NotificationCard>().Single();
                var inboxCard = inboxWindow.GetVisualDescendants().OfType<NotificationCard>().Single();
                Assert.AreEqual(normalCard.DataContext!.GetType(), inboxCard.DataContext!.GetType());
                var createdAtText = (string)inboxCard.DataContext.GetType().GetProperty("CreatedAtText")!.GetValue(inboxCard.DataContext)!;
                Assert.IsTrue(inboxWindow.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == createdAtText));
                foreach (var card in new[] { normalCard, inboxCard })
                {
                    CollectionAssert.Contains(card.Classes.ToArray(), severity.ToString().ToLowerInvariant());
                    var icon = card.FindControl<PathIcon>("SeverityIcon")!;
                    Assert.AreSame(card.FindResource($"NotificationCard{resourceKey}IconPathData"), icon.Data);
                    Assert.AreEqual(45d, card.GetVisualDescendants().OfType<ProgressBar>().Single().Value);
                    var background = (ISolidColorBrush)card.FindControl<Border>("NotificationCardBorder")!.Background!;
                    var expectedBackground = (ISolidColorBrush)card.FindResource(
                        dark ? ThemeVariant.Dark : ThemeVariant.Light, "KitopiaToastBackgroundBrush")!;
                    Assert.AreEqual(expectedBackground.Color, background.Color);
                    Assert.AreEqual(expectedBackground.Opacity, background.Opacity);
                    var buttons = card.GetVisualDescendants().OfType<Button>()
                        .Where(button => button.Classes.Contains("notification-action")).ToArray();
                    Assert.HasCount(3, buttons);
                    CollectionAssert.AreEqual(message.Actions.Select(action => action.Label).ToArray(), buttons.Select(button => button.Content).ToArray());
                    Assert.IsTrue(buttons[0].Classes.Contains("primary"));
                    foreach (var control in card.GetVisualDescendants().OfType<Control>()
                                 .Where(control => control.IsEffectivelyVisible && control is Button or TextBlock or ProgressBar))
                    {
                        var point = control.TranslatePoint(default, card)!.Value;
                        Assert.IsTrue(point.X >= -0.5 && point.X + control.Bounds.Width <= card.Bounds.Width + 0.5,
                            $"{control.GetType().Name} exceeds card width at {width}.");
                    }
                }
                Assert.AreEqual(
                    normalCard.FindControl<Border>("NotificationCardBorder")!.CornerRadius,
                    inboxCard.FindControl<Border>("NotificationCardBorder")!.CornerRadius);
                Assert.AreEqual(normalCard.FindControl<PathIcon>("SeverityIcon")!.Foreground, inboxCard.FindControl<PathIcon>("SeverityIcon")!.Foreground);
            }
            finally
            {
                normal.Shutdown();
                suppressed.Shutdown();
                Lang.Current.UseLanguage(originalLanguage);
            }
            return true;
        });
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task DesktopCard_DismissalStopsClicksAndReleasesTimers(bool animated, bool clickAction)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var previousMotion = Motion.IsEnabled;
            var service = new DesktopNotificationService();
            try
            {
                Motion.IsEnabled = animated;
                var clicks = 0;
                var actions = 0;
                var message = new NotificationMessage
                {
                    Title = "Phone", Body = "Offer", Duration = TimeSpan.FromMinutes(1), OnClick = () => clicks++,
                    Actions = [new NotificationAction { Label = "Accept", Callback = () => actions++ }]
                };
                var add = typeof(DesktopNotificationService).GetMethod("AddOnUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var id = (Guid)add.Invoke(service, [message, false, false, null, false])!;
                var completion = GetField<Dictionary<Guid, TaskCompletionSource<bool>>>(service, "_dismissedTcsMap")[id].Task;
                var window = GetField<DesktopNotificationWindow>(service, "_notificationWindow");
                Dispatcher.UIThread.RunJobs();
                var card = window.GetVisualDescendants().OfType<NotificationCard>().Single();
                var item = (NotificationItemViewModel)card.DataContext!;
                Assert.AreEqual(animated, card.Classes.Contains("animated"));
                Assert.IsTrue(card.IsHitTestVisible);
                Control target = clickAction
                    ? card.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Accept"))
                    : card.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "Offer");
                // TextBlock spans the row but only the rendered text participates in hit testing.
                var point = target.TranslatePoint(new Point(clickAction ? target.Bounds.Width / 2 : 8,
                    target.Bounds.Height / 2), window)!.Value;
                var bounds = card.Bounds;
                window.MouseMove(point);
                Assert.IsTrue(target.IsPointerOver);
                Assert.AreEqual(bounds, card.Bounds);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);

                Assert.IsTrue(item.IsClosing);
                Assert.AreEqual(0, GetField<IDictionary>(service, "_autoCloseTimers").Count);
                var closing = GetField<Dictionary<Guid, DispatcherTimer>>(service, "_closingTimers");
                if (animated)
                {
                    Assert.IsFalse(card.IsHitTestVisible);
                    Assert.AreEqual(Motion.Exit, closing[id].Interval);
                    Assert.IsTrue(closing[id].IsEnabled);
                }
                else
                {
                    Assert.IsTrue(completion.IsCompletedSuccessfully);
                    Assert.IsEmpty(closing);
                }

                item.ClickCommand!.Execute(null);
                item.Actions[0].Command.Execute(null);
                Assert.AreEqual(clickAction ? 0 : 1, clicks);
                Assert.AreEqual(clickAction ? 1 : 0, actions);
                await completion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsEmpty(closing);
                Assert.IsFalse(window.IsVisible);
            }
            finally
            {
                Motion.IsEnabled = previousMotion;
                service.Shutdown();
            }
        });
    }

    [TestMethod]
    [DataRow("Accept", false)]
    [DataRow("Accept", true)]
    [DataRow("Reject", false)]
    [DataRow("Reject", true)]
    public async Task SuppressedOffer_ActionClick_InvokesOnlyActionAndRespectsDismissSetting(string actionText, bool dismiss)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var service = new DesktopNotificationService();
            var clicked = 0;
            var accepted = 0;
            var rejected = 0;
            try
            {
                var completion = Suppress(service, new NotificationMessage
                {
                    Title = "Phone", Body = "archive.zip", OnClick = () => clicked++,
                    Actions =
                    [
                        new NotificationAction { Label = "Accept", Callback = () => accepted++, DismissOnClick = dismiss, IsPrimary = true },
                        new NotificationAction { Label = "Reject", Callback = () => rejected++, DismissOnClick = dismiss }
                    ]
                });
                Assert.IsTrue(service.ToggleInboxWindow());
                var window = GetField<NotificationInboxWindow>(service, "_inboxWindow");
                Dispatcher.UIThread.RunJobs();
                var button = window.GetVisualDescendants().OfType<Button>().Single(value => Equals(value.Content, actionText));
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.AreEqual(actionText == "Accept" ? 1 : 0, accepted);
                Assert.AreEqual(actionText == "Reject" ? 1 : 0, rejected);
                Assert.AreEqual(0, clicked);
                Assert.AreEqual(dismiss, completion.IsCompletedSuccessfully);
                Assert.AreEqual(!dismiss, service.HasUnread);
            }
            finally
            {
                service.Shutdown();
            }
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SuppressedProgress_UpdatedAndFinished_PreservesLiveStateUntilDismissed(bool failed)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var service = new DesktopNotificationService();
            try
            {
                var add = typeof(DesktopNotificationService).GetMethod("AddOnUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var id = (Guid)add.Invoke(service, [new NotificationMessage { Title = "Phone", Body = "archive.zip", Duration = null }, true, true, null, true])!;
                var completion = GetField<Dictionary<Guid, TaskCompletionSource<bool>>>(service, "_dismissedTcsMap")[id].Task;
                var entries = GetField<IDictionary>(service, "_items");
                var handleType = typeof(DesktopNotificationService).GetNestedType("NotificationProgressHandle", BindingFlags.NonPublic)!;
                var handle = (INotificationProgress)Activator.CreateInstance(handleType,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [service, id], null)!;
                Assert.IsTrue(service.ToggleInboxWindow());
                var window = GetField<NotificationInboxWindow>(service, "_inboxWindow");
                Dispatcher.UIThread.RunJobs();
                await Task.Run(() => handle.Report(65, "Receiving 65%", "Tablet", false));
                Dispatcher.UIThread.RunJobs();
                var card = window.GetVisualDescendants().OfType<NotificationCard>().Single();
                var progress = card.GetVisualDescendants().OfType<ProgressBar>().Single();
                Assert.AreEqual(65d, progress.Value);
                Assert.IsFalse(progress.IsIndeterminate);
                Assert.IsTrue(card.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Receiving 65%"));
                if (failed) handle.Fail("Transfer failed", duration: TimeSpan.FromMilliseconds(1));
                else handle.Complete("Saved", duration: TimeSpan.FromMilliseconds(1));
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(failed ? 65d : 100d, progress.Value);
                CollectionAssert.Contains(card.Classes.ToArray(), failed ? "error" : "success");
                Assert.AreSame(card.FindResource(failed ? "NotificationCardErrorIconPathData" : "NotificationCardSuccessIconPathData"),
                    card.FindControl<PathIcon>("SeverityIcon")!.Data);
                Assert.AreEqual(0, GetField<IDictionary>(service, "_autoCloseTimers").Count);
                Assert.IsFalse(completion.IsCompleted);
                handle.Dismiss();
                Assert.IsTrue(completion.IsCompletedSuccessfully);
                Assert.IsFalse(service.HasUnread);
                Assert.AreEqual(0, entries.Count);
                handle.Report(75);
                Assert.AreEqual(0, entries.Count);
            }
            finally
            {
                service.Shutdown();
            }
            return true;
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OpenLatest_DismissSetting_PreservesOtherNotifications(bool dismiss)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var service = new DesktopNotificationService();
            var clicked = 0;
            try
            {
                var older = Suppress(service, new NotificationMessage { Title = "Older", Body = "Message" });
                var latest = Suppress(service, new NotificationMessage
                {
                    Title = "Latest", Body = "Message", OnClick = () => clicked++, DismissOnClick = dismiss
                });
                Assert.IsTrue(service.OpenLatestUnread());
                Assert.AreEqual(1, clicked);
                Assert.AreEqual(dismiss, latest.IsCompletedSuccessfully);
                Assert.IsFalse(older.IsCompleted);
                Assert.AreEqual(dismiss ? 1 : 2, GetField<IDictionary>(service, "_items").Count);
            }
            finally
            {
                service.Shutdown();
            }
        });
    }

    private static Task Suppress(DesktopNotificationService service, NotificationMessage message)
    {
        var add = typeof(DesktopNotificationService).GetMethod("AddOnUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var id = (Guid)add.Invoke(service, [message, true, false, null, false])!;
        return GetField<Dictionary<Guid, TaskCompletionSource<bool>>>(service, "_dismissedTcsMap")[id].Task;
    }

    private static T GetField<T>(DesktopNotificationService service, string name) =>
        (T)typeof(DesktopNotificationService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
}
