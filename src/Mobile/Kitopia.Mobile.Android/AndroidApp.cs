using System;
using Android.Animation;
using Android.App;
using Android.Provider;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Kitopia.Feature.Avalonia;
using Kitopia.Feature.DeviceCommunication.Diagnostics;
using Kitopia.Mobile.Services;

namespace Kitopia.Mobile;

[Application]
public sealed class AndroidApp : AvaloniaAndroidApplication<App>
{
    public AndroidApp(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        Motion.IsEnabled = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? ValueAnimator.AreAnimatorsEnabled()
            : Settings.Global.GetFloat(ContentResolver, Settings.Global.AnimatorDurationScale, 1f) > 0;
        DeviceCommunicationDiagnostics.Current = new AndroidDeviceCommunicationDiagnostics();
        MobilePlatformRuntime.Current = new AndroidPlatformRuntimeFeatures();
        NativeNotifier.Current = new AndroidNativeNotifier(this);
        _ = builder;
        return AppBootstrap.BuildAvaloniaApp().UseAndroid();
    }
}
