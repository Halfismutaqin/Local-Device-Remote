using System.Net.Sockets;
using RemoteDesk.Core.Models;
using RemoteDesk.Host.Clipboard;
using RemoteDesk.Host.FileTransfer;
using RemoteDesk.Host.Video;
using RemoteDesk.Network.Transport;

namespace RemoteDesk.Host;

internal sealed class HostIncomingSession : IAsyncDisposable
{
    private readonly TcpClient _tcpClient;
    private readonly CancellationTokenSource _cts = new();
    private int _disposed;

    public HostIncomingSession(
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
        HostVideoStreamPipeline videoPipeline,
        HostFileTransferHandler fileTransferHandler,
        HostClipboardSyncService clipboardSyncService)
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
        LastActivityUtc = ConnectedAtUtc;
        _tcpClient = tcpClient;
        FrameStream = frameStream;
        VideoPipeline = videoPipeline;
        FileTransferHandler = fileTransferHandler;
        ClipboardSyncService = clipboardSyncService;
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
    public DateTimeOffset LastActivityUtc { get; set; }
    public int? LatencyMs { get; set; }
    public FrameStream FrameStream { get; }
    public HostVideoStreamPipeline VideoPipeline { get; }
    public HostFileTransferHandler FileTransferHandler { get; }
    public HostClipboardSyncService ClipboardSyncService { get; }
    public CancellationToken CancellationToken => _cts.Token;

    public ActiveSessionInfo ToSessionInfo() => new(
        SessionId,
        RemoteDeviceName,
        RemoteIpAddress,
        RemotePort,
        SessionDirection.IncomingHost,
        ConnectedAtUtc,
        RemoteUserName,
        LatencyMs,
        "Terhubung (Host)",
        SecurityProtocol,
        AuthMethod);

    public async Task RequestDisconnectAsync(string reason, CancellationToken cancellationToken = default)
    {
        try
        {
            var payload = TransportPayloadSerializer.SerializeJson(new DisconnectPayload { Reason = reason });
            await FrameStream.WriteFrameAsync(FrameType.Disconnect, payload, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Best effort notify before close
        }

        await CancelAndCloseAsync().ConfigureAwait(false);
    }

    public async Task CancelAndCloseAsync()
    {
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
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await ClipboardSyncService.DisposeAsync().ConfigureAwait(false);
        await FileTransferHandler.DisposeAsync().ConfigureAwait(false);
        await VideoPipeline.DisposeAsync().ConfigureAwait(false);
        await CancelAndCloseAsync().ConfigureAwait(false);
        await FrameStream.DisposeAsync().ConfigureAwait(false);
        _tcpClient.Dispose();
        _cts.Dispose();
    }
}
