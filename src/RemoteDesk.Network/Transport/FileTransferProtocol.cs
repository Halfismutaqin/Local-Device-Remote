using System.Buffers.Binary;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Network.Transport;

public enum FileControlAction
{
    ListDirectoryRequest = 1,
    ListDirectoryResponse = 2,
    UploadOffer = 3,
    DownloadRequest = 4,
    TransferDecision = 5,
    TransferComplete = 6,
    TransferCancel = 7
}

public sealed class FileControlMessage
{
    public FileControlAction Action { get; set; }
    public string RequestId { get; set; } = string.Empty;
    public string TransferId { get; set; } = string.Empty;
    public string? Path { get; set; }
    public string? ParentPath { get; set; }
    public string? FileName { get; set; }
    public long FileSizeBytes { get; set; }
    public bool Accepted { get; set; }
    public string? Reason { get; set; }
    public string? Sha256Hex { get; set; }
    public bool UseActiveContextDirectory { get; set; }
    public bool OverwriteExisting { get; set; }
    public float? DropNormalizedX { get; set; }
    public float? DropNormalizedY { get; set; }
    public string? ResolvedTargetDirectory { get; set; }
    public List<RemoteFileEntry>? Entries { get; set; }
}

public readonly record struct FileChunkPacket(
    Guid TransferId,
    long Offset,
    byte[] Data);

/// <summary>
/// Binary framing for raw file chunks (zero Base64 overhead):
/// [0..16] TransferId (Guid bytes) | [16..24] Offset (Int64 BigEndian) | [24..] Raw chunk bytes
/// </summary>
public static class FileChunkSerializer
{
    public const int HeaderBytes = 24;
    public const int DefaultChunkSize = 64 * 1024; // 64 KB chunks balance throughput and low-latency video/input multiplexing

    public static byte[] Serialize(Guid transferId, long offset, ReadOnlySpan<byte> data)
    {
        var buffer = new byte[HeaderBytes + data.Length];
        transferId.TryWriteBytes(buffer.AsSpan(0, 16));
        BinaryPrimitives.WriteInt64BigEndian(buffer.AsSpan(16, 8), offset);
        data.CopyTo(buffer.AsSpan(HeaderBytes));
        return buffer;
    }

    public static bool TryDeserialize(ReadOnlySpan<byte> payload, out FileChunkPacket packet)
    {
        if (payload.Length < HeaderBytes)
        {
            packet = default;
            return false;
        }

        var id = new Guid(payload.Slice(0, 16));
        long offset = BinaryPrimitives.ReadInt64BigEndian(payload.Slice(16, 8));
        if (offset < 0)
        {
            packet = default;
            return false;
        }

        var data = payload.Length > HeaderBytes ? payload.Slice(HeaderBytes).ToArray() : Array.Empty<byte>();
        packet = new FileChunkPacket(id, offset, data);
        return true;
    }
}
