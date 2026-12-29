using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;

namespace KitopiaEx;

internal static class Host
{
    internal static IServiceProvider Services => Require(Kitopia.ServiceProvider);

    internal static T Require<T>(T? value, [CallerArgumentExpression(nameof(value))] string? name = null)
        where T : class => value ?? throw new InvalidOperationException($"{name} has not been initialized by Kitopia.");

    // UI feedback is secondary to the action. Never log the body: it can contain clipboard or OCR text.
    internal static async Task NotifyAsync(string title, string body, NotificationSeverity severity)
    {
        try
        {
            var notifications = Kitopia.Notifications ?? Services.GetRequiredService<INotificationService>();
            await notifications.NotifyAsync(title, body, severity);
        }
        catch (Exception exception)
        {
            if (Kitopia.Logger is { } logger)
                logger.Warning("KitopiaEx could not display {Severity} notification {Title}: {ErrorType}",
                    severity, title, exception.GetType().Name);
            else
                Console.Error.WriteLine($"KitopiaEx could not display {severity} notification {title}: {exception.GetType().Name}");
        }
    }
}
