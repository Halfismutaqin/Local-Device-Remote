using RemoteDesk.Core.Models;

namespace RemoteDesk.Core.Abstractions;

public sealed record LanAdapterInfo(
    string Name,
    string Description,
    string IpAddress,
    string SubnetMask,
    string BroadcastAddress,
    bool IsWireless);

public interface INetworkInterfaceService
{
    IReadOnlyList<LanAdapterInfo> GetActiveLanAdapters();
    string GetPrimaryLocalIpAddress();
    LocalEndpointInfo GetLocalEndpointInfo(string deviceId, int controlPort, int discoveryPort, HostServiceState hostState);
}
