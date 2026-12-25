using System;
using Avalonia.Controls;
using Avalonia.Threading;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Services;

public sealed class WindowFeedbackService(INotificationService notifications) : IWindowFeedbackService
{
    public void Show(Window owner, NotificationMessage message)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(message);

        if (Dispatcher.UIThread.CheckAccess())
        {
            ShowOnUiThread(owner, message);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ShowOnUiThread(owner, message));
        }
    }

    public void Clear(Window owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (WindowFeedbackHost.TryGetHost(owner, out var host)) host.Clear();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (WindowFeedbackHost.TryGetHost(owner, out var host)) host.Clear();
            });
        }
    }

    private void ShowOnUiThread(Window owner, NotificationMessage message)
    {
        if (owner.IsVisible && WindowFeedbackHost.TryGetHost(owner, out var host))
        {
            host.Show(message);
            return;
        }

        // Fallback to L3 so feedback is never silently dropped when a window is hidden or has no host.
        _ = notifications.NotifyAsync(message);
    }
}
