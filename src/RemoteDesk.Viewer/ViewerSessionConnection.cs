using System.Diagnostics;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Models;
using RemoteDesk.Network.Transport;
using RemoteDesk.Viewer.FileTransfer;
using RemoteDesk.Viewer.Video;

namespace RemoteDesk.Viewer;

internal sealed class ViewerSessionConnection : IAsyncDisposable
{
    private readonly TcpClient _tcpClient;
    private readonly FrameStream _frameStream;
    private readonly RemoteDeskOptions _options;
    private readonly ILogger _logger;
    private readonly Action<ViewerSessionConnection> _onUpdated;
    private readonly Action<SessionVideoFrameEventArgs> _onVideoFrame;
    private readonly Action<SessionMonitorsEventArgs> _onMonitorsReceived;
    private readonly Action<SessionClipboardEventArgs> _onClipboardUpdated;
    private readonly Func<ViewerSessionConnection, SessionEndStatus, string, Task> _onClosed;
    private readonly CancellationTokenSource _cts = new();
    private readonly MediaFoundationH264Decoder _decoder = new();
    private readonly ViewerFileTransferClient _fileTransferClient;
    private readonly Stopwatch _statsWindowClock = Stopwatch.StartNew();
    private readonly Channel<VideoFramePacket> _videoDecodeChannel = Channel.CreateBounded<VideoFramePacket>(
        new BoundedChannelOptions(24)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });

    private IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();
    private int _activeMonitorIndex;
    private VideoQualityPreset _currentQuality = VideoQualityPreset.Balanced;
    private string _captureBackend = "Windows Graphics Capture";
    private int _framesInWindow;
    private long _bytesInWindow;
    private double _currentFps;
    private double _currentBitrateKbps;
    private bool _awaitingKeyFrame;
    private long _lastKeyFrameRequestMs;

    private Task? _readTask;
    private Task? _heartbeatTask;
    private Task? _decodeTask;
    private int _closedNotified;
    private int _disposed;

    public ViewerSessionConnection(
        string sessionId,
        string historyRecordId,
        string remoteDeviceName,
        string remoteUserName,
        string remoteIpAddress,
        int remotePort,
        string securityProtocol,
        string authMethod,
        TcpClient tcpClient,
        FrameStream frameStream,
        RemoteDeskOptions options,
        ILogger logger,
        Action<ViewerSessionConnection> onUpdated,
        Action<SessionVideoFrameEventArgs> onVideoFrame,
        Action<SessionMonitorsEventArgs> onMonitorsReceived,
        Action<FileTransferProgressInfo> onFileTransferUpdated,
        Action<SessionClipboardEventArgs> onClipboardUpdated,
        Func<ViewerSessionConnection, SessionEndStatus, string, Task> onClosed)
    {
        SessionId = sessionId;
        HistoryRecordId = historyRecordId;
        RemoteDeviceName = remoteDeviceName;
        RemoteUserName = remoteUserName;
        RemoteIpAddress = remoteIpAddress;
        RemotePort = remotePort;
        SecurityProtocol = securityProtocol;
        AuthMethod = authMethod;
        ConnectedAtUtc = DateTimeOffset.UtcNow;

        _tcpClient = tcpClient;
        _frameStream = frameStream;
        _options = options;
        _logger = logger;
        _onUpdated = onUpdated;
        _onVideoFrame = onVideoFrame;
        _onMonitorsReceived = onMonitorsReceived;
        _onClipboardUpdated = onClipboardUpdated;
        _onClosed = onClosed;
        _fileTransferClient = new ViewerFileTransferClient(sessionId, frameStream, onFileTransferUpdated, logger);
    }

    public string SessionId { get; }
    public string HistoryRecordId { get; }
    public string RemoteDeviceName { get; }
    public string RemoteUserName { get; }
    public string RemoteIpAddress { get; }
    public int RemotePort { get; }
    public string SecurityProtocol { get; }
    public string AuthMethod { get; }
    public DateTimeOffset ConnectedAtUtc { get; }
    public int? LatencyMs { get; private set; }
    public IReadOnlyList<MonitorInfo> Monitors => _monitors;
    public bool IsClosed => Volatile.Read(ref _closedNotified) != 0 || Volatile.Read(ref _disposed) != 0;

    public ActiveSessionInfo ToSessionInfo() => new(
        SessionId,
        RemoteDeviceName,
        RemoteIpAddress,
        RemotePort,
        SessionDirection.OutgoingViewer,
        ConnectedAtUtc,
        RemoteUserName,
        LatencyMs,
        "Terhubung (Viewer)",
        SecurityProtocol,
        AuthMethod);

    public void StartBackgroundLoops()
    {
        _decodeTask = Task.Run(() => VideoDecodeLoopAsync(_cts.Token), _cts.Token);
        _readTask = Task.Run(() => ReadLoopAsync(_cts.Token), _cts.Token);
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token), _cts.Token);
    }

    public async Task SendStreamConfigAsync(
        VideoQualityPreset quality,
        int monitorIndex,
        bool requestKeyFrame,
        bool requestMonitorRefresh = false,
        CancellationToken cancellationToken = default)
    {
        _currentQuality = quality;
        _activeMonitorIndex = monitorIndex;

        var payload = TransportPayloadSerializer.SerializeJson(new StreamConfigPayload
        {
            Quality = quality,
            MonitorIndex = monitorIndex,
            RequestKeyFrame = requestKeyFrame,
            RequestMonitorRefresh = requestMonitorRefresh,
            StreamEnabled = true
        });

        await _frameStream.WriteFrameAsync(FrameType.StreamConfig, payload, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetClipboardSyncEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var payload = TransportPayloadSerializer.SerializeJson(new ClipboardSyncPayload
        {
            Type = ClipboardMessageType.ViewerOptInChanged,
            ViewerOptIn = enabled
        });

        await _frameStream.WriteFrameAsync(FrameType.ClipboardText, payload, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendClipboardTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text) || text.Length > ClipboardSyncPayload.MaxTextLengthChars)
        {
            return;
        }

        var payload = TransportPayloadSerializer.SerializeJson(new ClipboardSyncPayload
        {
            Type = ClipboardMessageType.TextUpdate,
            ViewerOptIn = true,
            Text = text
        });

        await _frameStream.WriteFrameAsync(FrameType.ClipboardText, payload, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendInputEventAsync(RemoteInputEvent inputEvent, CancellationToken cancellationToken = default)
    {
        var payload = InputEventSerializer.Serialize(in inputEvent);
        await _frameStream.WriteFrameAsync(FrameType.InputEvent, payload, cancellationToken).ConfigureAwait(false);
    }

    public Task<RemoteDirectoryListing> ListRemoteDirectoryAsync(string? path, CancellationToken ct) =>
        _fileTransferClient.ListDirectoryAsync(path, ct);

    public Task<FileTransferResult> UploadFileAsync(string localFilePath, string? remoteDirectory, CancellationToken ct) =>
        _fileTransferClient.UploadFileAsync(localFilePath, remoteDirectory, ct);

    public Task<FileTransferResult> UploadFileAsync(string localFilePath, FileUploadOptions options, CancellationToken ct) =>
        _fileTransferClient.UploadFileAsync(localFilePath, options, ct);

    public Task<FileTransferResult> DownloadFileAsync(string remoteFilePath, string localDestinationPath, CancellationToken ct) =>
        _fileTransferClient.DownloadFileAsync(remoteFilePath, localDestinationPath, ct);

    public Task CancelFileTransferAsync(string transferId, CancellationToken ct) =>
        _fileTransferClient.CancelTransferAsync(transferId, ct);

    public IReadOnlyList<FileTransferProgressInfo> FileTransfers => _fileTransferClient.Transfers;

    public async Task DisconnectGracefullyAsync(string reason, CancellationToken cancellationToken = default)
    {
        try
        {
            var payload = TransportPayloadSerializer.SerializeJson(new DisconnectPayload { Reason = reason });
            await _frameStream.WriteFrameAsync(FrameType.Disconnect, payload, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Best effort
        }

        await NotifyClosedOnceAsync(SessionEndStatus.Completed, reason).ConfigureAwait(false);
        await DisposeAsync().ConfigureAwait(false);
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SendPingAsync(cancellationToken).ConfigureAwait(false);

            var interval = _options.SessionHeartbeatInterval > TimeSpan.FromMilliseconds(200)
                ? _options.SessionHeartbeatInterval
                : TimeSpan.FromSeconds(4);

            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await SendPingAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Viewer heartbeat stopped for session {SessionId}", SessionId);
            await NotifyClosedOnceAsync(SessionEndStatus.Disconnected, "Koneksi heartbeat terputus.").ConfigureAwait(false);
        }
    }

    private async Task SendPingAsync(CancellationToken cancellationToken)
    {
        var payload = TransportPayloadSerializer.SerializeTimestamp(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await _frameStream.WriteFrameAsync(FrameType.Ping, payload, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        var endStatus = SessionEndStatus.Disconnected;
        var reason = "Koneksi dengan Host terputus.";

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readTimeoutCts.CancelAfter(_options.SessionHeartbeatTimeout);

                ProtocolFrame? frame;
                try
                {
                    frame = await _frameStream.ReadFrameAsync(readTimeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    endStatus = SessionEndStatus.Disconnected;
                    reason = "Timeout — Host tidak merespons heartbeat.";
                    break;
                }

                if (frame is null)
                {
                    endStatus = SessionEndStatus.Disconnected;
                    reason = "Host menutup koneksi.";
                    break;
                }

                switch (frame.Type)
                {
                    case FrameType.Pong:
                        if (TransportPayloadSerializer.TryReadTimestamp(frame.Payload, out var sentMs))
                        {
                            var rtt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sentMs;
                            if (rtt is >= 0 and <= 10_000)
                            {
                                LatencyMs = (int)rtt;
                                _onUpdated(this);
                            }
                        }
                        break;

                    case FrameType.Ping:
                        await _frameStream.WriteFrameAsync(FrameType.Pong, frame.Payload, cancellationToken).ConfigureAwait(false);
                        break;

                    case FrameType.MonitorList:
                        HandleMonitorList(frame.Payload);
                        break;

                    case FrameType.VideoFrame:
                        HandleVideoFrame(frame.Payload);
                        break;

                    case FrameType.FileControl:
                        var fileCtrl = TransportPayloadSerializer.DeserializeJson<FileControlMessage>(frame.Payload);
                        if (fileCtrl is not null)
                        {
                            await _fileTransferClient.HandleControlAsync(fileCtrl).ConfigureAwait(false);
                        }
                        break;

                    case FrameType.FileChunk:
                        if (FileChunkSerializer.TryDeserialize(frame.Payload, out var fileChunk))
                        {
                            await _fileTransferClient.HandleChunkAsync(fileChunk, cancellationToken).ConfigureAwait(false);
                        }
                        break;

                    case FrameType.ClipboardText:
                        var clipPayload = TransportPayloadSerializer.DeserializeJson<ClipboardSyncPayload>(frame.Payload);
                        if (clipPayload is not null)
                        {
                            _onClipboardUpdated(new SessionClipboardEventArgs(
                                SessionId,
                                clipPayload.Text,
                                clipPayload.SyncAllowedByHost,
                                clipPayload.Type == ClipboardMessageType.TextUpdate,
                                clipPayload.StatusMessage));
                        }
                        break;

                    case FrameType.Disconnect:
                        var disc = TransportPayloadSerializer.DeserializeJson<DisconnectPayload>(frame.Payload);
                        endStatus = SessionEndStatus.Completed;
                        reason = string.IsNullOrWhiteSpace(disc?.Reason) ? "Sesi diakhiri oleh Host." : disc.Reason;
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            endStatus = SessionEndStatus.Completed;
            reason = "Sesi ditutup oleh Viewer.";
        }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException)
        {
            endStatus = SessionEndStatus.Disconnected;
            reason = $"Koneksi terputus: {ex.Message}";
        }
        catch (Exception ex)
        {
            endStatus = SessionEndStatus.Failed;
            reason = $"Kesalahan sesi: {ex.Message}";
            _logger.LogError(ex, "Unexpected error in Viewer read loop for session {SessionId}", SessionId);
        }
        finally
        {
            await NotifyClosedOnceAsync(endStatus, reason).ConfigureAwait(false);
            await DisposeAsync().ConfigureAwait(false);
        }
    }

    private void HandleMonitorList(byte[] payload)
    {
        var list = TransportPayloadSerializer.DeserializeJson<MonitorListPayload>(payload);
        if (list is null)
        {
            return;
        }

        _monitors = list.Monitors;
        _activeMonitorIndex = list.ActiveMonitorIndex;
        _captureBackend = string.IsNullOrWhiteSpace(list.CaptureBackend) ? "Windows Graphics Capture" : list.CaptureBackend;

        _onMonitorsReceived(new SessionMonitorsEventArgs(SessionId, _monitors, _activeMonitorIndex, _captureBackend));
    }

    private void HandleVideoFrame(byte[] payload)
    {
        if (!VideoFrameSerializer.TryDeserialize(payload, out var packet))
        {
            return;
        }

        // Enqueue onto dedicated H.264 decode thread so ReadLoopAsync NEVER stalls heartbeats or control frames
        if (!_videoDecodeChannel.Writer.TryWrite(packet))
        {
            // Viewer decode fell behind: flush stale frames and wait cleanly for the next IDR keyframe
            while (_videoDecodeChannel.Reader.TryRead(out _))
            {
            }

            if (packet.IsKeyFrame)
            {
                _videoDecodeChannel.Writer.TryWrite(packet);
            }
            else
            {
                _awaitingKeyFrame = true;
                RequestRecoveryKeyFrameIfDue();
            }
        }
    }

    private async Task VideoDecodeLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var packet in _videoDecodeChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_awaitingKeyFrame)
                {
                    if (!packet.IsKeyFrame)
                    {
                        RequestRecoveryKeyFrameIfDue();
                        continue;
                    }

                    _awaitingKeyFrame = false;
                }

                _bytesInWindow += packet.H264Data.Length;

                try
                {
                    var decodedFrames = _decoder.DecodeFrame(
                        packet.H264Data,
                        packet.Width,
                        packet.Height,
                        packet.TimestampMs,
                        packet.IsKeyFrame);

                    foreach (var decoded in decodedFrames)
                    {
                        _framesInWindow++;
                        var elapsedSec = _statsWindowClock.Elapsed.TotalSeconds;
                        if (elapsedSec >= 1.0)
                        {
                            _currentFps = _framesInWindow / elapsedSec;
                            _currentBitrateKbps = (_bytesInWindow * 8.0 / 1000.0) / elapsedSec;
                            _framesInWindow = 0;
                            _bytesInWindow = 0;
                            _statsWindowClock.Restart();
                        }

                        var stats = new StreamStatsSnapshot(
                            decoded.Width,
                            decoded.Height,
                            Math.Round(_currentFps, 1),
                            Math.Round(_currentBitrateKbps, 0),
                            "H.264 (Media Foundation)",
                            _captureBackend,
                            _activeMonitorIndex);

                        _onVideoFrame(new SessionVideoFrameEventArgs(SessionId, decoded, stats));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "H.264 decode error for session {SessionId}; resetting decoder and requesting keyframe.", SessionId);
                    _decoder.Reset();
                    _awaitingKeyFrame = true;
                    RequestRecoveryKeyFrameIfDue();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Viewer video decode loop ended for session {SessionId}.", SessionId);
        }
    }

    private void RequestRecoveryKeyFrameIfDue()
    {
        var nowMs = Environment.TickCount64;
        var prev = Interlocked.Read(ref _lastKeyFrameRequestMs);
        if (nowMs - prev < 1000)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastKeyFrameRequestMs, nowMs, prev) == prev)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await SendStreamConfigAsync(_currentQuality, _activeMonitorIndex, requestKeyFrame: true, cancellationToken: _cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore if closing
                }
            });
        }
    }

    private async Task NotifyClosedOnceAsync(SessionEndStatus status, string reason)
    {
        if (Interlocked.Exchange(ref _closedNotified, 1) == 0)
        {
            await _onClosed(this, status, reason).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _videoDecodeChannel.Writer.TryComplete();

        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore
        }

        try
        {
            _tcpClient.Close();
        }
        catch
        {
            // Ignore
        }

        // Wait for the dedicated H.264 decode task to exit before disposing the native MFT decoder
        if (_decodeTask is not null && Task.CurrentId != _decodeTask.Id)
        {
            try
            {
                await _decodeTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore timeout/cancellation
            }
        }

        await _fileTransferClient.DisposeAsync().ConfigureAwait(false);
        _decoder.Dispose();
        await _frameStream.DisposeAsync().ConfigureAwait(false);
        _tcpClient.Dispose();
        _cts.Dispose();
    }
}
