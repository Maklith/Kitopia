using PluginCore;
using PluginCore.Notifications;

namespace KitopiaTest.PluginSdk;

public sealed class BaselinePlugin : IPlugin
{
    private NotificationMessage? _message;

    public static IServiceProvider GetServiceProvider() => new Services();

    private sealed class Services : IServiceProvider
    {
        private readonly BaselinePlugin _plugin = new();

        public object? GetService(Type serviceType) => serviceType == typeof(BaselinePlugin) ? _plugin :
            serviceType == typeof(NotificationMessage) ? _plugin._message : null;
    }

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
