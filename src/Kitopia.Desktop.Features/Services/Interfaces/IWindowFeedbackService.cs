using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Features.Services.Interfaces;

/// <summary>
/// Window-level non-blocking feedback service (L2).
/// Falls back to desktop notifications (L3) when the owner window has no mounted host or is not visible.
/// </summary>
public interface IWindowFeedbackService
{
    void Show(Window owner, NotificationMessage message);

    void Clear(Window owner);

    internal static Task NotifyForegroundAsync(string title, string body, NotificationSeverity severity)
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
