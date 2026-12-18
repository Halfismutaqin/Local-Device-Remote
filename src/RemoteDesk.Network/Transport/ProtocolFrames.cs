using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteDesk.Network.Protocol;

namespace RemoteDesk.Network.Transport;

public enum FrameType : byte
{
    Hello = 0x01,
    HelloAck = 0x02,
    Ping = 0x03,
    Pong = 0x04,
    Disconnect = 0x05,

    // Stage 4: Video streaming & multi-monitor selection
    VideoFrame = 0x10,
    StreamConfig = 0x11,
    MonitorList = 0x12,

    // Reserved for upcoming stages
    InputEvent = 0x20,
    ClipboardText = 0x30,
    AuthChallenge = 0x40,
    // Stage 7: Encrypted File Transfer
    FileControl = 0x50,
    FileChunk = 0x51
}

public sealed record ProtocolFrame(FrameType Type, byte[] Payload);

public sealed class SessionHelloPayload
{
    public string Magic { get; set; } = ProtocolConstants.ApplicationProtocol;
    public int ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
    public string ViewerNodeId { get; set; } = string.Empty;
    public string ViewerDeviceName { get; set; } = Environment.MachineName;
    public string ViewerUserName { get; set; } = Environment.UserName;
    public string? AccessPassword { get; set; }
}

public sealed class SessionHelloAckPayload
{
    public bool Accepted { get; set; }
    public string? RejectReason { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string HostDeviceName { get; set; } = Environment.MachineName;
    public string HostUserName { get; set; } = Environment.UserName;
    public string OsVersion { get; set; } = "Windows";
    public string TlsProtocol { get; set; } = "TLS 1.3";
    public string HostCertFingerprint { get; set; } = string.Empty;
    public string AuthMethod { get; set; } = "Host Approval";
}

public sealed class DisconnectPayload
{
    public string Reason { get; set; } = string.Empty;
}

public static class TransportPayloadSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static byte[] SerializeJson<T>(T value) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions));

    public static T? DeserializeJson<T>(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(payload, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    public static byte[] SerializeTimestamp(long unixMs)
    {
        var buffer = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buffer, unixMs);
        return buffer;
    }

    public static bool TryReadTimestamp(ReadOnlySpan<byte> payload, out long unixMs)
    {
        if (payload.Length < 8)
        {
            unixMs = 0;
            return false;
        }

        unixMs = BinaryPrimitives.ReadInt64BigEndian(payload);
        return true;
    }
}
