using System.Buffers.Binary;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Network.Transport;

public sealed class StreamConfigPayload
{
    public VideoQualityPreset Quality { get; set; } = VideoQualityPreset.Balanced;
    public int MonitorIndex { get; set; } = 0;
    public bool RequestKeyFrame { get; set; }
    public bool RequestMonitorRefresh { get; set; }
    public bool StreamEnabled { get; set; } = true;
}

public sealed class MonitorListPayload
{
    public List<MonitorInfo> Monitors { get; set; } = new();
    public int ActiveMonitorIndex { get; set; }
    public string CaptureBackend { get; set; } = "Windows Graphics Capture";
}

public readonly record struct VideoFramePacket(
    int Width,
    int Height,
    long TimestampMs,
    bool IsKeyFrame,
    byte[] H264Data);

public static class VideoFrameSerializer
{
    public const int HeaderBytes = 17;

    public static byte[] Serialize(int width, int height, long timestampMs, bool isKeyFrame, ReadOnlySpan<byte> h264Data)
    {
        var buffer = new byte[HeaderBytes + h264Data.Length];
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(4, 4), height);
        BinaryPrimitives.WriteInt64BigEndian(buffer.AsSpan(8, 8), timestampMs);
        buffer[16] = isKeyFrame ? (byte)1 : (byte)0;
        h264Data.CopyTo(buffer.AsSpan(HeaderBytes));
        return buffer;
    }

    public static bool TryDeserialize(ReadOnlySpan<byte> payload, out VideoFramePacket packet)
    {
        if (payload.Length <= HeaderBytes)
        {
            packet = default;
            return false;
        }

        var width = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(0, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(4, 4));
        var timestampMs = BinaryPrimitives.ReadInt64BigEndian(payload.Slice(8, 8));
        var isKeyFrame = (payload[16] & 1) != 0;

        if (width <= 0 || height <= 0 || width > 8192 || height > 8192)
        {
            packet = default;
            return false;
        }

        var h264Data = payload.Slice(HeaderBytes).ToArray();
        packet = new VideoFramePacket(width, height, timestampMs, isKeyFrame, h264Data);
        return true;
    }
}
