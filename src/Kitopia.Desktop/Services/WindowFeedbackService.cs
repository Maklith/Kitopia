using System;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Threading;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Features.Services.Interfaces;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Services;

public sealed class WindowFeedbackService(INotificationService notifications) : IWindowFeedbackService
{
    private static readonly ConditionalWeakTable<Window, WindowFeedbackHost> Hosts = new();

    internal static void Register(Window owner, WindowFeedbackHost host)
    {
        Hosts.AddOrUpdate(owner, host);
    }

    internal static void Unregister(Window owner, WindowFeedbackHost host)
    {
        if (Hosts.TryGetValue(owner, out var current) && ReferenceEquals(current, host))
        {
            Hosts.Remove(owner);
        }
    }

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
            if (Hosts.TryGetValue(owner, out var host)) host.Clear();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (Hosts.TryGetValue(owner, out var host)) host.Clear();
            });
        }
    }

    private void ShowOnUiThread(Window owner, NotificationMessage message)
    {
        if (owner.IsVisible && Hosts.TryGetValue(owner, out var host))
        {
            host.Show(message);
            return;
        }

        // Fallback to L3 so feedback is never silently dropped when a window is hidden or has no host.
        _ = notifications.NotifyAsync(message);
    }
}
