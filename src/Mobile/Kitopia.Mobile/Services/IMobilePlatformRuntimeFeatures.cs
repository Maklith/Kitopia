using Microsoft.Extensions.DependencyInjection;

namespace Kitopia.Mobile.Services;

public interface IMobilePlatformRuntimeFeatures
{
    string DefaultDeviceName { get; }
    string OperatingSystemName { get; }
    bool SupportsMulticastDiscovery => true;

    IServiceProvider BuildServices(IServiceCollection services) => services.BuildServiceProvider();

    IMobileCommunicationRuntime WrapCommunicationRuntime(IMobileCommunicationRuntime innerRuntime);
}
