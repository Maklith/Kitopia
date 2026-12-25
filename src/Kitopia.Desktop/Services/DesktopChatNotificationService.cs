using System;
using System.Threading.Tasks;
using Kitopia.Feature.DeviceCommunication.Application;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Services;

public sealed class DesktopChatNotificationSink(INotificationService notifications) : IChatNotificationSink
{
    public bool IncomingMessagesHandledExternally => true;

    public Task ShowAsync(
        string header,
        string text,
        ChatNotificationKind kind = ChatNotificationKind.Information,
        bool persistent = false)
    {
        return notifications.NotifyAsync(new NotificationMessage
        {
            Title = header,
            Body = text,
            Severity = kind switch
            {
                ChatNotificationKind.Success => NotificationSeverity.Success,
                ChatNotificationKind.Warning => NotificationSeverity.Warning,
                ChatNotificationKind.Error => NotificationSeverity.Error,
                _ => NotificationSeverity.Info
            },
            Duration = persistent ? null : TimeSpan.FromSeconds(5)
        });
    }
}
