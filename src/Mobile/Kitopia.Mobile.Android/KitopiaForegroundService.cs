using System;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;
using Kitopia.Feature.DeviceCommunication.Diagnostics;

namespace Kitopia.Mobile;

[Service(ForegroundServiceType = ForegroundService.TypeDataSync, Exported = false)]
public sealed class KitopiaForegroundService : Service
{
    private const int NotificationId = 1;
    private const string ChannelId = "kitopia_service";
    private const string ChannelName = "后台服务";
    private const string LogCategory = "AndroidForegroundService";

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        try
        {
            var notification = BuildNotification();
            if (notification is null)
            {
                StopSelf();
                BackgroundServiceUnavailable("Could not create the foreground service notification.");
                return StartCommandResult.NotSticky;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
            }
            else
            {
                StartForeground(NotificationId, notification);
            }
        }
        catch (Exception error) when (error is Java.Lang.IllegalStateException or Java.Lang.SecurityException)
        {
            StopSelf();
            BackgroundServiceUnavailable(error.Message);
            return StartCommandResult.NotSticky;
        }

        _ = EnsureCommunicationHostStartedAsync();
        return StartCommandResult.Sticky;
    }

    public override void OnTimeout(int startId, ForegroundService fgsType)
    {
        // Android 15 allows only a few seconds to stop. Do not wait for BLE or socket teardown.
        StopSelf();
        BackgroundServiceUnavailable($"Foreground service timed out (startId={startId}, type={fgsType}).");
    }

    internal static void BackgroundServiceUnavailable(string reason)
    {
        DeviceCommunicationDiagnostics.Warning(LogCategory, reason);
        if (Avalonia.Application.Current is App app)
            _ = StopBackgroundHostAsync(app);
    }

    private static async Task StopBackgroundHostAsync(App app)
    {
        try
        {
            await app.StopBackgroundCommunicationAsync();
        }
        catch (Exception error)
        {
            DeviceCommunicationDiagnostics.Error(LogCategory, "Failed to stop background communication.", error);
        }
    }

    public override void OnDestroy()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(24))
            StopForeground(StopForegroundFlags.Remove);
        else
            StopForeground(true);
        base.OnDestroy();
    }

    private Notification? BuildNotification()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            if (GetSystemService(NotificationService) is not NotificationManager notificationManager)
                return null;

            var channel = new NotificationChannel(ChannelId, ChannelName, NotificationImportance.Low)
            {
                Description = "保持 Kitopia 在后台运行",
                LockscreenVisibility = NotificationVisibility.Public
            };
            notificationManager.CreateNotificationChannel(channel);
        }

        var builder = AndroidNativeNotifier.CreateNotificationBuilder(
            this, ChannelId, "Kitopia 正在运行", "设备发现和消息接收中");
        builder.SetOngoing(true);
        builder.SetPriority(NotificationCompat.PriorityLow);
        return builder.Build();
    }

    private static async Task EnsureCommunicationHostStartedAsync()
    {
        if (Avalonia.Application.Current is not App app)
        {
            DeviceCommunicationDiagnostics.Warning(
                LogCategory,
                "Avalonia application is unavailable; foreground service cannot resume communication host.");
            return;
        }

        try
        {
            await app.ResumeAsync();
            DeviceCommunicationDiagnostics.Info(LogCategory, "Communication host resumed by foreground service.");
        }
        catch (Exception ex)
        {
            DeviceCommunicationDiagnostics.Error(
                LogCategory,
                "Failed to resume communication host from foreground service.",
                ex);
        }
    }
}
