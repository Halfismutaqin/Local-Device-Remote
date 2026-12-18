using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Network.Discovery;
using RemoteDesk.Network.Security;

namespace RemoteDesk.Network;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddRemoteDeskNetwork(this IServiceCollection services)
    {
        services.AddSingleton<INetworkInterfaceService, LocalNetworkInterfaceService>();
        services.AddSingleton<INodeCertificateProvider, NodeCertificateProvider>();
        services.AddSingleton<ILanSubnetScanner, LanSubnetScanner>();
        services.AddSingleton<UdpDeviceDiscoveryService>();
        services.AddSingleton<IDeviceDiscoveryService>(sp => sp.GetRequiredService<UdpDeviceDiscoveryService>());
        services.AddHostedService(sp => sp.GetRequiredService<UdpDeviceDiscoveryService>());
        return services;
    }
}
