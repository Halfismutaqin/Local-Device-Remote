using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Models;
using RemoteDesk.Network.Discovery;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class LanSubnetScannerTests
{
    [Theory]
    [InlineData("192.168.100.123", "255.255.255.0", "192.168.100.1", "192.168.100.254")]
    [InlineData("10.10.5.20", "255.255.0.0", "10.10.5.1", "10.10.5.254")]
    [InlineData("172.16.4.130", "255.255.255.128", "172.16.4.129", "172.16.4.254")]
    public void GetDefaultRangeForAdapter_ComputesExpectedLocalSubnetRange(
        string localIp,
        string mask,
        string expectedStart,
        string expectedEnd)
    {
        var scanner = new LanSubnetScanner(new StubNet(localIp), NullLogger<LanSubnetScanner>.Instance);
        var (start, end) = scanner.GetDefaultRangeForAdapter(localIp, mask);

        Assert.Equal(expectedStart, start);
        Assert.Equal(expectedEnd, end);
    }

    [Fact]
    public void EnumerateRange_ValidatesLanBoundsAndRejectsInvalidOrOversizedRanges()
    {
        var valid = LanSubnetScanner.EnumerateRange("192.168.1.10", "192.168.1.15");
        Assert.Equal(6, valid.Count);
        Assert.Equal("192.168.1.10", valid[0].ToString());
        Assert.Equal("192.168.1.15", valid[^1].ToString());

        // Reversed range rejected
        Assert.Throws<ArgumentException>(() => LanSubnetScanner.EnumerateRange("192.168.1.20", "192.168.1.10"));

        // Public IP range rejected (LAN-only policy)
        Assert.Throws<ArgumentException>(() => LanSubnetScanner.EnumerateRange("8.8.8.1", "8.8.8.10"));

        // Oversized range (> 1024 hosts) rejected
        Assert.Throws<ArgumentException>(() => LanSubnetScanner.EnumerateRange("10.0.0.1", "10.0.10.1"));
    }

    [Fact]
    public async Task ScanRangeAsync_DetectsActiveLdrTcpPortOnLoopback()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var scanner = new LanSubnetScanner(new StubNet("192.168.100.123"), NullLogger<LanSubnetScanner>.Instance);
        var progressEvents = new List<LanScanProgress>();
        var progress = new SyncProgress<LanScanProgress>(p => progressEvents.Add(p));

        var results = await scanner.ScanRangeAsync("127.0.0.1", "127.0.0.1", port, progress);

        Assert.Single(results);
        Assert.Equal("127.0.0.1", results[0].IpAddress);
        Assert.True(results[0].IsLdrPortOpen);
        Assert.Equal("LDR Aktif", results[0].StatusLabel);
        Assert.NotEmpty(progressEvents);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class StubNet(string ip) : INetworkInterfaceService
    {
        public IReadOnlyList<LanAdapterInfo> GetActiveLanAdapters() =>
        [
            new LanAdapterInfo("Ethernet", "LAN", ip, "255.255.255.0", "192.168.100.255", false)
        ];

        public string GetPrimaryLocalIpAddress() => ip;

        public LocalEndpointInfo GetLocalEndpointInfo(string deviceId, int controlPort, int discoveryPort, HostServiceState hostState) =>
            new()
            {
                DeviceId = deviceId,
                MachineName = deviceId,
                PrimaryIpAddress = ip,
                AllLocalIpAddresses = [ip],
                ControlPort = controlPort,
                DiscoveryPort = discoveryPort,
                HostState = hostState
            };
    }
}
