using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteDesk.Network.Protocol;

namespace RemoteDesk.Network.Discovery;

public enum DiscoveryPacketType
{
    Announce = 1,
    DiscoverProbe = 2,
    AnnounceReply = 3,
    Goodbye = 4
}

public sealed class DiscoveryPacket
{
    public const int MaxPacketBytes = 2048;

    public string Magic { get; set; } = ProtocolConstants.ApplicationProtocol;
    public int ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
    public DiscoveryPacketType Type { get; set; }
    public string NodeId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public int ControlPort { get; set; } = ProtocolConstants.DefaultTcpControlPort;
    public string OsVersion { get; set; } = "Windows";
    public bool AcceptingConnections { get; set; } = true;
    public long SentAtUnixMs { get; set; }
    public long? EchoSentAtUnixMs { get; set; }
}

public static class DiscoveryPacketSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static byte[] Serialize(DiscoveryPacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        var json = JsonSerializer.Serialize(packet, JsonOptions);
        return Encoding.UTF8.GetBytes(json);
    }

    public static bool TryDeserialize(ReadOnlySpan<byte> payload, out DiscoveryPacket? packet)
    {
        packet = null;

        if (payload.IsEmpty || payload.Length > DiscoveryPacket.MaxPacketBytes)
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<DiscoveryPacket>(payload, JsonOptions);
            if (parsed is null)
            {
                return false;
            }

            if (!string.Equals(parsed.Magic, ProtocolConstants.ApplicationProtocol, StringComparison.Ordinal))
            {
                return false;
            }

            if (parsed.ProtocolVersion != ProtocolConstants.ProtocolVersion)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(parsed.NodeId) || string.IsNullOrWhiteSpace(parsed.DeviceName))
            {
                return false;
            }

            if (parsed.ControlPort is < 1 or > 65535)
            {
                return false;
            }

            if (!Enum.IsDefined(parsed.Type))
            {
                return false;
            }

            packet = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
