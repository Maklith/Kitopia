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
        var foreground = ServiceManager.Services.GetService<IWindowTool>()?.GetForegroundWindow();
        if (foreground is not null && ServiceManager.Services.GetService<IWindowFeedbackService>() is { } feedback)
        {
            feedback.Show(foreground, message);
            return Task.CompletedTask;
        }
        return ServiceManager.Services.GetRequiredService<INotificationService>().NotifyAsync(message);
    }
}
