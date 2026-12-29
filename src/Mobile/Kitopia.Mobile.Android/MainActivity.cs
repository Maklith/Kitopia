using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Avalonia;
using Avalonia.Android;

namespace Kitopia.Mobile;

[Activity(
    Label = "Kitopia Mobile",
    Theme = "@style/Theme.AppCompat.Light.NoActionBar",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity
{
    private const int PostNotificationsPermissionRequestCode = 1001;
    private bool _notificationPermissionRequested;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Shiny.Hosting.Host.Lifecycle.OnActivityOnCreate(this, savedInstanceState);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        Shiny.Hosting.Host.Lifecycle.OnRequestPermissionsResult(this, requestCode, permissions, grantResults);
        if (requestCode == PostNotificationsPermissionRequestCode && Avalonia.Application.Current is App app)
            _ = app.ResumeAsync();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Shiny.Hosting.Host.Lifecycle.OnNewIntent(this, intent);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        Shiny.Hosting.Host.Lifecycle.OnActivityResult(this, requestCode, resultCode, data);
    }

    protected override void OnResume()
    {
        base.OnResume();
        var waitingForNotificationPermission = RequestNotificationPermissionIfNeeded();
        StopKeepAliveService();
        if (Avalonia.Application.Current is App app)
        {
            app.SetActivityActive(true);
            if (!waitingForNotificationPermission) _ = app.ResumeAsync();
        }
    }

    protected override void OnPause()
    {
        if (Avalonia.Application.Current is App app)
        {
            app.SetActivityActive(false);
        }

        // Keep the process (discovery + listener) alive in the background via a foreground service
        // instead of tearing the communication host down. This lets messages keep arriving and the
        // file picker (which briefly backgrounds the app) no longer drops the peer connection.
        StartKeepAliveService();
        base.OnPause();
    }

    private void StartKeepAliveService()
    {
        var intent = new Intent(this, typeof(KitopiaForegroundService));
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                StartForegroundService(intent);
            else
                StartService(intent);
        }
        catch (Exception error) when (error is Java.Lang.IllegalStateException or Java.Lang.SecurityException)
        {
            KitopiaForegroundService.BackgroundServiceUnavailable(error.Message);
        }
    }

    private void StopKeepAliveService()
    {
        StopService(new Intent(this, typeof(KitopiaForegroundService)));
    }

    private bool RequestNotificationPermissionIfNeeded()
    {
        if (_notificationPermissionRequested || !OperatingSystem.IsAndroidVersionAtLeast(33) ||
            CheckSelfPermission(Android.Manifest.Permission.PostNotifications) == Permission.Granted)
            return false;

        _notificationPermissionRequested = true;
        RequestPermissions(
            new[] { Android.Manifest.Permission.PostNotifications },
            PostNotificationsPermissionRequestCode);
        return true;
    }
}
