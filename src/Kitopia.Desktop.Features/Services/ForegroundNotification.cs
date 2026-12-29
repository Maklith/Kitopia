using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Features.Services;

internal static class ForegroundNotification
{
    public static Task NotifyAsync(string title, string body, NotificationSeverity severity)
    {
        var message = new NotificationMessage
        {
            Title = title,
            Body = body,
            Severity = severity,
            Duration = NotificationMessage.GetDefaultDuration(severity)
        };
        var services = ServiceManager.RequiredServices;
        var foreground = services.GetService<IWindowTool>()?.GetForegroundWindow();
        if (foreground is not null && services.GetService<IWindowFeedbackService>() is { } feedback)
        {
            feedback.Show(foreground, message);
            return Task.CompletedTask;
        }
        return services.GetRequiredService<INotificationService>().NotifyAsync(message);
    }
}
