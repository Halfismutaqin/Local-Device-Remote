using RemoteDesk.Core.Validation;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class IpAddressValidatorTests
{
    [Theory]
    [InlineData("192.168.1.11", "192.168.1.11", 49153, true)]
    [InlineData("192.168.1.11:50000", "192.168.1.11", 50000, true)]
    [InlineData("10.0.12.5", "10.0.12.5", 49153, true)]
    [InlineData("172.16.4.20:49153", "172.16.4.20", 49153, true)]
    [InlineData("127.0.0.1", "127.0.0.1", 49153, true)]
    [InlineData("8.8.8.8", "8.8.8.8", 49153, false)]
    public void ParseAndValidate_ValidIpInputs_ReturnsExpectedResult(
        string input,
        string expectedIp,
        int expectedPort,
        bool expectedIsLan)
    {
        var result = IpAddressValidator.ParseAndValidate(input, defaultPort: 49153);

        Assert.True(result.IsValid);
        Assert.Equal(expectedIp, result.NormalizedIp);
        Assert.Equal(expectedPort, result.Port);
        Assert.Equal(expectedIsLan, result.IsPrivateOrLoopbackLan);
        Assert.Null(result.ErrorMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-an-ip")]
    [InlineData("192.168.1")]
    [InlineData("192.168.1.999")]
    [InlineData("192.168.1.10:0")]
    [InlineData("192.168.1.10:70000")]
    [InlineData("192.168.1.10:abc")]
    public void ParseAndValidate_InvalidInputs_ReturnsFailure(string input)
    {
        var result = IpAddressValidator.ParseAndValidate(input);

        Assert.False(result.IsValid);
        Assert.NotNull(result.ErrorMessage);
    }
}
