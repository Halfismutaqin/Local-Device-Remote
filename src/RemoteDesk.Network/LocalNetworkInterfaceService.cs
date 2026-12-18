using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Validation;

namespace RemoteDesk.Network;

public sealed class LocalNetworkInterfaceService : INetworkInterfaceService
{
    public IReadOnlyList<LanAdapterInfo> GetActiveLanAdapters()
    {
        var adapters = new List<(LanAdapterInfo Info, int Priority)>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            var ipProps = nic.GetIPProperties();
            var hasGateway = ipProps.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);

            foreach (var unicast in ipProps.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                if (IPAddress.IsLoopback(unicast.Address))
                {
                    continue;
                }

                var mask = unicast.IPv4Mask ?? IPAddress.Parse("255.255.255.0");
                var broadcast = CalculateBroadcastAddress(unicast.Address, mask);
                var isWireless = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                var isVirtual = IsLikelyVirtualAdapter(nic.Name, nic.Description);
                var isPrivate = IpAddressValidator.IsPrivateOrLoopback(unicast.Address);

                int priority = 0;
                if (hasGateway) priority += 100;
                if (isPrivate) priority += 50;
                if (!isVirtual) priority += 40;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet) priority += 20;
                else if (isWireless) priority += 10;

                adapters.Add((new LanAdapterInfo(
                    nic.Name,
                    nic.Description,
                    unicast.Address.ToString(),
                    mask.ToString(),
                    broadcast.ToString(),
                    isWireless), priority));
            }
        }

        return adapters
            .OrderByDescending(x => x.Priority)
            .Select(x => x.Info)
            .ToList();
    }

    public string GetPrimaryLocalIpAddress()
    {
        var adapters = GetActiveLanAdapters();
        return adapters.Count > 0 ? adapters[0].IpAddress : "127.0.0.1";
    }

    public LocalEndpointInfo GetLocalEndpointInfo(string deviceId, int controlPort, int discoveryPort, HostServiceState hostState)
    {
        var adapters = GetActiveLanAdapters();
        var ipList = adapters.Select(a => a.IpAddress).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var primary = ipList.Count > 0 ? ipList[0] : "127.0.0.1";

        return new LocalEndpointInfo
        {
            DeviceId = deviceId,
            MachineName = Environment.MachineName,
            UserName = Environment.UserName,
            PrimaryIpAddress = primary,
            AllLocalIpAddresses = ipList,
            ControlPort = controlPort,
            DiscoveryPort = discoveryPort,
            HostState = hostState
        };
    }

    public static IPAddress CalculateBroadcastAddress(IPAddress ipAddress, IPAddress subnetMask)
    {
        var ipBytes = ipAddress.GetAddressBytes();
        var maskBytes = subnetMask.GetAddressBytes();
        if (ipBytes.Length != 4 || maskBytes.Length != 4)
        {
            return IPAddress.Broadcast;
        }

        var broadcastBytes = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            broadcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
        }

        return new IPAddress(broadcastBytes);
    }

    private static bool IsLikelyVirtualAdapter(string name, string description)
    {
        var combined = $"{name} {description}";
        return combined.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("VMware", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("WSL", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Loopback", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase);
    }
}
