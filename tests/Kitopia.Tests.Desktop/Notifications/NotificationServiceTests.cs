using System.Collections;
using System.Reflection;
using Avalonia;
using Kitopia.Desktop.Services;
using PluginCore.Notifications;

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
