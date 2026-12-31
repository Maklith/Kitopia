using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Services;
using PluginCore.Notifications;
using Vanara.PInvoke;

namespace KitopiaTest;

[TestClass]
[DoNotParallelize]
public sealed class NotificationServiceTests
{
    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        if (Environment.GetEnvironmentVariable("KITOPIA_RUN_WINDOWS_UI_TESTS") != "1")
            return;

        if (Application.Current is null)
        {
            AppBuilder.Configure<Kitopia.Desktop.App>()
                .UsePlatformDetect()
                .SetupWithoutStarting();
        }
    }

    [TestMethod]
    [TestCategory("WindowsIntegration")]
    public async Task NotifyAsync_WhenUiDispatcherUnavailable_StillInvokesOnDismiss()
    {
        if (Environment.GetEnvironmentVariable("KITOPIA_RUN_WINDOWS_UI_TESTS") != "1")
            Assert.Inconclusive("Set KITOPIA_RUN_WINDOWS_UI_TESTS=1 and run NotificationServiceTests separately from headless tests.");

        var service = new DesktopNotificationService();
        var dismissed = false;

        await service.NotifyAsync(new NotificationMessage
        {
            Title = "title",
            Body = "body",
            OnDismiss = () => dismissed = true
        });

        Assert.IsTrue(dismissed);
    }

    [TestMethod]
    [TestCategory("WindowsIntegration")]
    public async Task NotifyAsync_InUiEnvironment_InvokesOnDismissAfterRemoval()
    {
        if (Environment.GetEnvironmentVariable("KITOPIA_RUN_WINDOWS_UI_TESTS") != "1")
            Assert.Inconclusive("Set KITOPIA_RUN_WINDOWS_UI_TESTS=1 and run NotificationServiceTests separately from headless tests.");

        var service = new DesktopNotificationService();
        service.Initialize();

        var dismissed = false;
        var itemCountWhenDismissRuns = -1;

        await service.NotifyAsync(new NotificationMessage
        {
            Title = "title",
            Body = "body",
            Duration = TimeSpan.FromMilliseconds(20),
            OnDismiss = () =>
            {
                dismissed = true;
                itemCountWhenDismissRuns = GetActiveCount(service);
            }
        });

        Assert.IsTrue(dismissed);
        Assert.AreEqual(0, itemCountWhenDismissRuns);
    }

    [TestMethod]
    [TestCategory("WindowsIntegration")]
    public void DesktopNotificationWindow_AfterWarmupAndShow_KeepsCompactSize()
    {
        if (Environment.GetEnvironmentVariable("KITOPIA_RUN_WINDOWS_UI_TESTS") != "1")
            Assert.Inconclusive("Set KITOPIA_RUN_WINDOWS_UI_TESTS=1 and run NotificationServiceTests separately from headless tests.");

        var host = new NotificationHostViewModel();
        var window = new DesktopNotificationWindow { DataContext = host };
        try
        {
            window.Show();
            window.Hide();
            host.Items.Add(new NotificationItemViewModel(Guid.NewGuid(), new NotificationMessage
            {
                Title = "Kitopia", Body = new string('A', 180)
            }, () => { }));
            window.Show();
            var frame = new DispatcherFrame();
            using var timer = DispatcherTimer.RunOnce(() => frame.Continue = false, TimeSpan.FromMilliseconds(350));
            Dispatcher.UIThread.PushFrame(frame);

            Assert.AreEqual(380d, window.ClientSize.Width, 1);
            Assert.AreEqual(520d, window.ClientSize.Height, 1);
            var card = window.GetVisualDescendants().OfType<NotificationCard>().Single();
            Assert.IsTrue(card.Bounds.Width is > 0 and <= 380);
            var hwnd = window.TryGetPlatformHandle()!.Handle;
            User32.GetWindowRgnBox(hwnd, out var initial);
            Assert.IsTrue(initial.Top > 0 && initial.Bottom > initial.Top, "Blank space above the card must pass through clicks.");

            host.Items[0].Body = "Short";
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            User32.GetWindowRgnBox(hwnd, out var compact);
            Assert.IsTrue(compact.Top > initial.Top, "The region must shrink when live content reflows.");
            var top = card.TranslatePoint(default, window)!.Value.Y * window.RenderScaling;
            Assert.IsTrue(compact.Top <= top && compact.Bottom >= top + card.Bounds.Height * window.RenderScaling);
            Console.WriteLine($"Toast: {window.ClientSize}, scaling: {window.RenderScaling}, card: {card.Bounds}");
        }
        finally
        {
            window.Close();
        }
    }

    [TestMethod]
    public void NotificationMessage_DurationPolicy_MatchesSeverityAndActions()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(4), NotificationMessage.GetActionableDuration(NotificationSeverity.Info, true));
        Assert.AreEqual(TimeSpan.FromSeconds(4), NotificationMessage.GetActionableDuration(NotificationSeverity.Success, false));
        Assert.AreEqual(TimeSpan.FromSeconds(6), NotificationMessage.GetActionableDuration(NotificationSeverity.Warning, false));
        Assert.IsNull(NotificationMessage.GetActionableDuration(NotificationSeverity.Warning, true));
        Assert.AreEqual(TimeSpan.FromSeconds(6), NotificationMessage.GetActionableDuration(NotificationSeverity.Error, false));
        Assert.IsNull(NotificationMessage.GetActionableDuration(NotificationSeverity.Error, true));
    }

    private static int GetActiveCount(DesktopNotificationService service)
    {
        var field = typeof(DesktopNotificationService).GetField("_items", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field);
        return ((IDictionary)field.GetValue(service)!).Count;
    }
}
