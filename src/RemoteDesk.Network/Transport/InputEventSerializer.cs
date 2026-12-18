using System.Buffers.Binary;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Network.Transport;

/// <summary>
/// Compact 18-byte fixed binary codec for low-latency mouse and keyboard remote input events.
/// Layout: [0] EventType | [1] ButtonOrFlags | [2..4] VK | [4..6] ScanCode | [6..10] NormX | [10..14] NormY | [14..18] WheelDelta
/// </summary>
public static class InputEventSerializer
{
    public const int PacketSize = 18;

    public static byte[] Serialize(in RemoteInputEvent ev)
    {
        var buffer = new byte[PacketSize];
        buffer[0] = (byte)ev.EventType;
        buffer[1] = ev.EventType is RemoteInputEventType.KeyDown or RemoteInputEventType.KeyUp
            ? (byte)(ev.IsExtendedKey ? 1 : 0)
            : (byte)ev.MouseButton;

        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(2, 2), ev.VirtualKey);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(4, 2), ev.ScanCode);
        BinaryPrimitives.WriteSingleBigEndian(buffer.AsSpan(6, 4), Math.Clamp(ev.NormalizedX, 0f, 1f));
        BinaryPrimitives.WriteSingleBigEndian(buffer.AsSpan(10, 4), Math.Clamp(ev.NormalizedY, 0f, 1f));
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(14, 4), ev.WheelDelta);
        return buffer;
    }

    public static bool TryDeserialize(ReadOnlySpan<byte> payload, out RemoteInputEvent ev)
    {
        if (payload.Length != PacketSize)
        {
            ev = default;
            return false;
        }

        var eventType = (RemoteInputEventType)payload[0];
        if (!Enum.IsDefined(eventType))
        {
            ev = default;
            return false;
        }

        bool isKeyEvent = eventType is RemoteInputEventType.KeyDown or RemoteInputEventType.KeyUp;
        var button = isKeyEvent ? RemoteMouseButton.None : (RemoteMouseButton)payload[1];
        if (!isKeyEvent && !Enum.IsDefined(button))
        {
            ev = default;
            return false;
        }

        bool isExtended = isKeyEvent && (payload[1] & 1) != 0;
        ushort vk = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2, 2));
        ushort scan = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(4, 2));
        float normX = BinaryPrimitives.ReadSingleBigEndian(payload.Slice(6, 4));
        float normY = BinaryPrimitives.ReadSingleBigEndian(payload.Slice(10, 4));
        int wheelDelta = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(14, 4));

        if (float.IsNaN(normX) || float.IsInfinity(normX) || float.IsNaN(normY) || float.IsInfinity(normY))
        {
            ev = default;
            return false;
        }

        ev = new RemoteInputEvent(
            eventType,
            Math.Clamp(normX, 0f, 1f),
            Math.Clamp(normY, 0f, 1f),
            button,
            Math.Clamp(wheelDelta, -4800, 4800),
            vk,
            scan,
            isExtended);

        return true;
    }
}
