using System.Buffers.Binary;

namespace RemoteDesk.Network.Transport;

/// <summary>
/// Thread-safe binary length-prefixed framing over any Stream (NetworkStream now, SslStream TLS 1.3 in Stage 6).
/// Wire layout: [4-byte BigEndian PayloadLength][1-byte FrameType][PayloadLength bytes]
/// </summary>
public sealed class FrameStream : IAsyncDisposable
{
    public const int HeaderSize = 5;
    public const int DefaultMaxPayloadBytes = 16 * 1024 * 1024; // 16 MB cap for future video/file frames

    private readonly Stream _stream;
    private readonly int _maxPayloadBytes;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _disposed;

    public FrameStream(Stream stream, int maxPayloadBytes = DefaultMaxPayloadBytes)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _maxPayloadBytes = maxPayloadBytes;
    }

    public async Task WriteFrameAsync(FrameType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(FrameStream));
        }

        if (payload.Length > _maxPayloadBytes)
        {
            throw new InvalidOperationException($"Frame payload length ({payload.Length}) exceeds limit ({_maxPayloadBytes}).");
        }

        var header = new byte[HeaderSize];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), payload.Length);
        header[4] = (byte)type;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(FrameStream));
            }

            await _stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            if (!payload.IsEmpty)
            {
                await _stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            }

            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<ProtocolFrame?> ReadFrameAsync(CancellationToken cancellationToken = default)
    {
        var header = new byte[HeaderSize];
        var read = await ReadExactOrEofAsync(header, cancellationToken).ConfigureAwait(false);
        if (!read)
        {
            return null;
        }

        var payloadLength = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        var frameType = (FrameType)header[4];

        if (payloadLength < 0 || payloadLength > _maxPayloadBytes)
        {
            throw new InvalidDataException($"Invalid frame payload length: {payloadLength}.");
        }

        var payload = payloadLength == 0 ? Array.Empty<byte>() : new byte[payloadLength];
        if (payloadLength > 0)
        {
            await _stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        }

        return new ProtocolFrame(frameType, payload);
    }

    private async Task<bool> ReadExactOrEofAsync(byte[] buffer, CancellationToken cancellationToken)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var bytesRead = await _stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                if (totalRead == 0)
                {
                    return false; // Clean EOF
                }

                throw new EndOfStreamException("Connection closed mid-frame header.");
            }

            totalRead += bytesRead;
        }

        return true;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        // Do not dispose _writeLock synchronously while a concurrent writer may still be releasing it;
        // SemaphoreSlim has no unmanaged handle unless AvailableWaitHandle is touched.
        return _stream.DisposeAsync();
    }
}
