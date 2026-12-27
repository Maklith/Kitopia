using PluginCore;
using PluginCore.Notifications;

namespace KitopiaTest.PluginSdk;

public sealed class BaselinePlugin : IPlugin, IServiceProvider
{
    private NotificationMessage? _message;

    public static IServiceProvider GetServiceProvider() => new BaselinePlugin();

    public object? GetService(Type serviceType) => serviceType == typeof(NotificationMessage) ? _message : null;

    public void OnEnabled(IServiceProvider serviceProvider, Dictionary<string, IServiceProvider> dependencyServiceProviders)
    {
        _message = new NotificationMessage
        {
            Title = "Baseline plugin",
            Body = ServiceManager.Version,
            Duration = NotificationMessage.GetActionableDuration(NotificationSeverity.Warning, true)
        };
    }

    public void OnDisabled() => _message = null;
}
