using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Services;
using Kitopia.Feature.Localization;
using PluginCore.Notifications;
using Ursa.Controls;
using Point = Avalonia.Point;

namespace KitopiaTest;

[TestClass]
[DoNotParallelize]
public sealed class NotificationDialogInteractionTests
{
    [TestMethod]
    [DataRow("zh-CN")]
    [DataRow("en-US")]
    public async Task UpdateNotification_SilentOptInFitsToRightOfCancel(string language)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var originalLanguage = Lang.Current.Language;
            var card = new Kitopia.Desktop.Controls.NotificationCard();
            // 380px host minus padding, card margins and space for a scrollbar.
            var window = new Window { Content = card, Width = 336, Height = 250 };
            try
            {
                Lang.Current.UseLanguage(language);
                var item = new NotificationItemViewModel(Guid.NewGuid(), new NotificationMessage
                {
                    Title = "Kitopia", Body = "1.1.0", IsDismissible = false
                }, () => { });
                foreach (var key in new[] { "download_and_update", "cancel", "allow_silent_updates" })
                    item.Actions.Add(new NotificationActionViewModel(Lang.Get("lang.kitopia." + key), item.Actions.Count == 0, () => { }));
                card.DataContext = item;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var buttons = card.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("notification-action")).ToArray();
                Assert.HasCount(3, buttons);
                var cancel = buttons[1].TranslatePoint(default, card)!.Value;
                var optIn = buttons[2].TranslatePoint(default, card)!.Value;
                Assert.AreEqual(cancel.Y, optIn.Y);
                Assert.IsTrue(optIn.X >= cancel.X + buttons[1].Bounds.Width);
                Assert.IsTrue(buttons[2].Bounds.Width > 0 && optIn.X + buttons[2].Bounds.Width <= card.Bounds.Width);
            }
            finally
            {
                window.Close();
                Lang.Current.UseLanguage(originalLanguage);
            }
            return true;
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SelectOptionAsync_HoverKeepsConfirmationVisibleAndClickable(bool dark)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var window = new Window
            {
                Content = new OverlayDialogHost { IsAnimationDisabled = true }, Width = 800, Height = 600,
                RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var selectionTask = new DesktopPromptService().SelectOptionAsync(window, new SelectionPromptRequest
                {
                    Title = "Upload scenario",
                    Body = "Description",
                    FieldLabel = "Visibility",
                    Options = ["Private", "Public"],
                    InitialOption = "Private",
                    ConfirmLabel = "Upload"
                });
                Dispatcher.UIThread.RunJobs();

                var dialog = window.GetVisualDescendants().OfType<ModalPromptContent>().Single();
                var button = dialog.GetVisualDescendants().OfType<Button>()
                    .Single(item => Equals(item.Content, "Upload"));
                var presenter = button.GetVisualDescendants().OfType<ContentPresenter>()
                    .Single(item => item.Name == "PART_ContentPresenter");
                var bounds = button.Bounds;
                Assert.IsTrue(bounds.Width > 0 && bounds.Height > 0);
                foreach (var position in new[]
                         {
                             new Point(3, 3), new Point(bounds.Width / 2, bounds.Height / 2),
                             new Point(14, bounds.Height / 2), new Point(bounds.Width - 3, bounds.Height - 3)
                         })
                {
                    var point = button.TranslatePoint(position, window)!.Value;
                    for (var i = 0; i < 3; i++)
                    {
                        window.MouseMove(point);
                        Dispatcher.UIThread.RunJobs();
                        Assert.IsTrue(button.IsPointerOver, $"Button lost hover at {position}.");
                        Assert.IsTrue(button.IsVisible);
                        Assert.AreEqual(bounds, button.Bounds, "Hover changed the button layout.");
                        var brush = presenter.Background as ISolidColorBrush;
                        Assert.IsNotNull(brush, $"Button background disappeared at {position}.");
                        Assert.IsTrue(brush.Color.A > 0);
                        var text = presenter.GetVisualDescendants().OfType<TextBlock>().Single();
                        Assert.IsTrue(text.IsVisible);
                        Assert.IsTrue(text.Bounds.Width > 0 && text.Bounds.Height > 0);
                        Assert.IsNotNull(text.Foreground);
                    }
                }

                var clickPoint = button.TranslatePoint(new Point(3, bounds.Height / 2), window)!.Value;
                window.MouseDown(clickPoint, MouseButton.Left);
                window.MouseUp(clickPoint, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("Private", await selectionTask.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            finally
            {
                window.Close();
            }
            return true;
        });
    }

    [TestMethod]
    public async Task WindowFeedbackService_WithMountedHost_ShowsAndClearsInWindow()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var host = new WindowFeedbackHost();
            var window = new Window { Content = host, Width = 600, Height = 300 };
            var fallback = new RecordingNotificationService();
            var service = new WindowFeedbackService(fallback);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(WindowFeedbackHost.TryGetHost(window, out var registeredHost));
                Assert.AreSame(host, registeredHost);
                service.Show(window, new NotificationMessage
                {
                    Title = "Inline Notice",
                    Body = "Saved in window",
                    Severity = NotificationSeverity.Success,
                    Duration = null
                });
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, host.ActiveCount);
                Assert.IsEmpty(fallback.Messages);
                Assert.IsTrue(host.IsHitTestVisible);
                var closeIcon = host.GetVisualDescendants()
                    .OfType<Avalonia.Controls.Shapes.Path>()
                    .Single(path => path.FindAncestorOfType<Button>() is not null);
                Assert.IsNotNull(closeIcon.Data);

                service.Clear(window);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, host.ActiveCount);
                Assert.IsFalse(host.IsHitTestVisible);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
            Assert.IsFalse(WindowFeedbackHost.TryGetHost(window, out _));
            return true;
        });
    }

    [TestMethod]
    public async Task WindowFeedbackService_WithoutHost_FallsBackToDesktopNotification()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var window = new Window { Width = 300, Height = 200 };
            var fallback = new RecordingNotificationService();
            var service = new WindowFeedbackService(fallback);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                service.Show(window, new NotificationMessage
                {
                    Title = "Fallback",
                    Body = "No host mounted",
                    Severity = NotificationSeverity.Warning
                });
                Assert.HasCount(1, fallback.Messages);
                Assert.AreEqual("Fallback", fallback.Messages[0].Title);
            }
            finally
            {
                window.Close();
            }
            return true;
        });
    }

    [TestMethod]
    public async Task WindowFeedbackHost_ClickClearAndThrowingAction_PreserveLifecycle()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var host = new WindowFeedbackHost();
            var window = new Window { Content = host, Width = 600, Height = 300 };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var clicked = 0;
                var dismissed = 0;
                host.Show(new NotificationMessage
                {
                    Title = "Clickable",
                    Body = "Tap me",
                    Duration = null,
                    DismissOnClick = true,
                    OnClick = () => clicked++,
                    OnDismiss = () => dismissed++
                });
                Dispatcher.UIThread.RunJobs();
                var card = host.GetVisualDescendants().OfType<Border>()
                    .Single(item => item.Classes.Contains("feedback-banner"));
                var cardPoint = card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value;
                window.MouseDown(cardPoint, MouseButton.Left);
                window.MouseUp(cardPoint, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, clicked);
                Assert.AreEqual(1, dismissed);
                Assert.AreEqual(0, host.ActiveCount);

                var actionDismissed = 0;
                host.Show(new NotificationMessage
                {
                    Title = "Action",
                    Body = "Throws",
                    Duration = null,
                    Actions = [new NotificationAction { Label = "Boom", DismissOnClick = true, Callback = () => throw new InvalidOperationException("boom") }],
                    OnDismiss = () => actionDismissed++
                });
                Dispatcher.UIThread.RunJobs();
                var actionButton = host.GetVisualDescendants().OfType<Button>()
                    .Single(item => Equals(item.Content, "Boom"));
                actionButton.Command!.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, actionDismissed);
                Assert.AreEqual(0, host.ActiveCount);

                var cleared = 0;
                host.Show(new NotificationMessage
                {
                    Title = "Cleared",
                    Body = "Wait",
                    Duration = null,
                    OnDismiss = () => cleared++
                });
                Dispatcher.UIThread.RunJobs();
                host.Clear();
                Assert.AreEqual(1, cleared);
                Assert.AreEqual(0, host.ActiveCount);
            }
            finally
            {
                window.Close();
            }
            return true;
        });
    }

    [TestMethod]
    public async Task DesktopPromptService_ShowDialogAsync_GuardsMissingHostDuplicatesAndHiddenOwner()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var prompt = new DesktopPromptService();
            var bareWindow = new Window { Width = 300, Height = 200 };
            try
            {
                bareWindow.Show();
                Dispatcher.UIThread.RunJobs();
                await prompt.ShowDialogAsync(bareWindow, new NoticeDialogRequest { Title = "No host", Body = "Body" });
                Assert.IsFalse(await prompt.ConfirmAsync(bareWindow, new ConfirmationRequest
                {
                    Title = "No host", Body = "Body", ConfirmLabel = "OK", CancelLabel = "Cancel"
                }));
                Assert.IsNull(await prompt.SelectOptionAsync(bareWindow, new SelectionPromptRequest
                {
                    Title = "No host", Body = "Body", Options = ["A"], ConfirmLabel = "OK"
                }));
            }
            finally
            {
                bareWindow.Close();
            }

            var hostWindow = new Window
            {
                Content = new OverlayDialogHost { IsAnimationDisabled = true },
                Width = 600,
                Height = 400
            };
            try
            {
                hostWindow.Show();
                Dispatcher.UIThread.RunJobs();
                var first = prompt.ShowDialogAsync(hostWindow, new NoticeDialogRequest
                {
                    Title = "First", Body = "Body", CanLightDismiss = false
                });
                Dispatcher.UIThread.RunJobs();
                await prompt.ShowDialogAsync(hostWindow, new NoticeDialogRequest
                {
                    Title = "Second", Body = "Body", CanLightDismiss = false
                });
                Dispatcher.UIThread.RunJobs();
                Assert.HasCount(1, hostWindow.GetVisualDescendants().OfType<ModalPromptContent>().ToArray());

                hostWindow.Hide();
                Dispatcher.UIThread.RunJobs();
                await first.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                hostWindow.Close();
            }
            return true;
        });
    }

    [TestMethod]
    public async Task DesktopPromptService_UrsaWindow_FindsBuiltInDialogHostAndCancelsOnHide()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var window = new UrsaWindow { Width = 600, Height = 400 };
            var prompt = new DesktopPromptService();
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var dialogTask = prompt.ShowDialogAsync(window, new NoticeDialogRequest
                {
                    Title = "Ursa dialog",
                    Body = "Uses built-in PART_DialogHost",
                    CanLightDismiss = false
                });
                Dispatcher.UIThread.RunJobs();
                Assert.HasCount(1, window.GetVisualDescendants().OfType<ModalPromptContent>().ToArray());
                window.Hide();
                Dispatcher.UIThread.RunJobs();
                await dialogTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                window.Close();
            }
            return true;
        });
    }

    [TestMethod]
    public async Task ModalPromptViewModel_ThrowingAction_StillClosesWhenDismissOnClick()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var closed = false;
            var vm = new ModalPromptViewModel(new NoticeDialogRequest
            {
                Title = "Title",
                Body = "Body",
                Actions = [new NotificationAction { Label = "Fail", DismissOnClick = true, Callback = () => throw new InvalidOperationException("fail") }]
            });
            vm.RequestClose += (_, _) => closed = true;
            vm.Actions[0].Command.Execute(null);
            Assert.IsTrue(closed);
            return true;
        });
    }

    private sealed class RecordingNotificationService : INotificationService
    {
        public List<NotificationMessage> Messages { get; } = [];
        public Task NotifyAsync(string title, string body, NotificationSeverity severity = NotificationSeverity.Info) =>
            NotifyAsync(new NotificationMessage { Title = title, Body = body, Severity = severity });
        public Task NotifyAsync(NotificationMessage message)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }
        public INotificationProgress StartProgress(string title, string body,
            NotificationSeverity severity = NotificationSeverity.Info, double initialPercent = 0,
            bool isIndeterminate = false) => throw new NotSupportedException();
    }
}
