using System.Net;
using RemoteDesk.Network;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class LocalNetworkInterfaceServiceTests
{
    [Theory]
    [InlineData("192.168.1.10", "255.255.255.0", "192.168.1.255")]
    [InlineData("10.10.5.20", "255.255.0.0", "10.10.255.255")]
    [InlineData("172.16.4.12", "255.255.252.0", "172.16.7.255")]
    public void CalculateBroadcastAddress_ReturnsExpectedSubnetBroadcast(
        string ip,
        string mask,
        string expectedBroadcast)
    {
        var actual = LocalNetworkInterfaceService.CalculateBroadcastAddress(
            IPAddress.Parse(ip),
            IPAddress.Parse(mask));

        Assert.Equal(expectedBroadcast, actual.ToString());
    }

    [Fact]
    public void GetPrimaryLocalIpAddress_ReturnsValidIpString()
    {
        var service = new LocalNetworkInterfaceService();
        var ip = service.GetPrimaryLocalIpAddress();

        Assert.True(IPAddress.TryParse(ip, out _));
    }
}
