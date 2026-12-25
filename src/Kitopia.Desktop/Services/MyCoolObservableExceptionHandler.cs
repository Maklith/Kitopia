using System;
using System.Diagnostics;
using System.Reactive.Concurrency;
using Kitopia.Desktop.Features.Services;
using Kitopia.Feature.Localization;
using PluginCore;
using PluginCore.Notifications;
using ReactiveUI;
using Serilog;

namespace Kitopia.Desktop.Services;

public class MyCoolObservableExceptionHandler : IObserver<Exception>
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<MyCoolObservableExceptionHandler>();

    public void OnNext(Exception value)
    {
        if (Debugger.IsAttached) Debugger.Break();
        Logger.Error(value, "");
        if (ServiceManager.Services.GetService(typeof(INotificationService)) is INotificationService notifications)
        {
            _ = notifications.NotifyAsync(Lang.Get("lang.kitopia.error"), value.ToString(), NotificationSeverity.Error);
        }
        RxSchedulers.MainThreadScheduler.Schedule(() => { throw value; });
    }

    public void OnError(Exception error)
    {
        if (Debugger.IsAttached) Debugger.Break();
        Logger.Error(error, "");
        if (ServiceManager.Services.GetService(typeof(INotificationService)) is INotificationService notifications)
        {
            _ = notifications.NotifyAsync(Lang.Get("lang.kitopia.error"), error.ToString(), NotificationSeverity.Error);
        }
        RxSchedulers.MainThreadScheduler.Schedule(() => { throw error; });
    }

    public void OnCompleted()
    {
        if (Debugger.IsAttached) Debugger.Break();
        RxSchedulers.MainThreadScheduler.Schedule(() => { throw new NotImplementedException(); });
    }
}
