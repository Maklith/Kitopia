using System;
using Android.App;
using Android.Content;
using AndroidX.Core.App;
using Kitopia.Mobile.Services;

namespace Kitopia.Mobile;

public sealed class AndroidNativeNotifier : INativeNotifier
{
    private const string ChannelId = "kitopia_chat";
    private const string ChannelName = "设备消息";
    private const int NotificationIdBase = 1000;
    private static int _notificationIdCounter = NotificationIdBase;

    private readonly Context _context;

    public AndroidNativeNotifier(Context context)
    {
        _context = context;
        CreateChannel();
    }

    public void Show(string title, string message)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33)
            && _context.CheckSelfPermission(Android.Manifest.Permission.PostNotifications)
            != Android.Content.PM.Permission.Granted)
        {
            return;
        }

        var builder = CreateNotificationBuilder(_context, ChannelId, title, message);
        builder.SetAutoCancel(true);
        builder.SetPriority(NotificationCompat.PriorityHigh);

        if (builder.Build() is { } notification)
        {
            NotificationManagerCompat.From(_context)?.Notify(
                Interlocked.Increment(ref _notificationIdCounter), notification);
        }
    }

    internal static NotificationCompat.Builder CreateNotificationBuilder(
        Context context, string channelId, string title, string message)
    {
        var builder = new NotificationCompat.Builder(context, channelId);
        builder.SetSmallIcon(Android.Resource.Drawable.IcDialogInfo);
        builder.SetContentTitle(title);
        builder.SetContentText(message);

        if (context.PackageName is { } packageName &&
            context.PackageManager?.GetLaunchIntentForPackage(packageName) is { } intent)
        {
            var pendingIntent = PendingIntent.GetActivity(
                context, 0, intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            if (pendingIntent is not null)
                builder.SetContentIntent(pendingIntent);
        }

        return builder;
    }

    private void CreateChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;

        var channel = new NotificationChannel(
            ChannelId,
            ChannelName,
            NotificationImportance.High)
        {
            Description = "设备聊天的消息通知"
        };

        var notificationManager = _context.GetSystemService(Context.NotificationService)
            as NotificationManager;
        notificationManager?.CreateNotificationChannel(channel);
    }
}
