using Microsoft.Extensions.DependencyInjection;

namespace Kitopia.Mobile.Services;

public interface IMobilePlatformRuntimeFeatures
{
    string DefaultDeviceName { get; }
    string OperatingSystemName { get; }

    IServiceProvider BuildServices(IServiceCollection services) => services.BuildServiceProvider();

    IMobileCommunicationRuntime WrapCommunicationRuntime(IMobileCommunicationRuntime innerRuntime);
}
