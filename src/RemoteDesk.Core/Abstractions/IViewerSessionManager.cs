using RemoteDesk.Core.Models;

namespace RemoteDesk.Core.Abstractions;

public sealed record SessionDisconnectedEventArgs(
    string SessionId,
    string RemoteDeviceName,
    string RemoteIpAddress,
    string Reason);

public sealed record SessionVideoFrameEventArgs(
    string SessionId,
    DecodedVideoFrame Frame,
    StreamStatsSnapshot Stats);

public sealed record SessionMonitorsEventArgs(
    string SessionId,
    IReadOnlyList<MonitorInfo> Monitors,
    int ActiveMonitorIndex,
    string CaptureBackend);

public sealed record SessionClipboardEventArgs(
    string SessionId,
    string? Text,
    bool HostAllowsClipboardSync,
    bool IsTextUpdate,
    string? StatusMessage = null);

public interface IViewerSessionManager
{
    IReadOnlyList<ActiveSessionInfo> ActiveSessions { get; }
    int ActiveSessionCount { get; }
    event EventHandler? ActiveSessionsChanged;
    event EventHandler<SessionDisconnectedEventArgs>? SessionDisconnected;
    event EventHandler<SessionVideoFrameEventArgs>? VideoFrameReceived;
    event EventHandler<SessionMonitorsEventArgs>? MonitorListReceived;
    event EventHandler<FileTransferProgressInfo>? FileTransferUpdated;
    event EventHandler<SessionClipboardEventArgs>? ClipboardUpdated;

    IReadOnlyList<FileTransferProgressInfo> FileTransfers { get; }

    Task<ConnectionAttemptResult> ConnectAsync(string targetEndpoint, string? deviceName = null, string? accessPassword = null, CancellationToken cancellationToken = default);
    Task TrustCertificateAsync(string targetIp, string newFingerprint, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task UpdateStreamConfigAsync(string sessionId, VideoQualityPreset quality, int monitorIndex, bool requestKeyFrame = false, bool requestMonitorRefresh = false, CancellationToken cancellationToken = default);
    Task SendInputEventAsync(string sessionId, RemoteInputEvent inputEvent, CancellationToken cancellationToken = default);
    Task SetClipboardSyncEnabledAsync(string sessionId, bool enabled, CancellationToken cancellationToken = default);
    Task SendClipboardTextAsync(string sessionId, string text, CancellationToken cancellationToken = default);
    Task<RemoteDirectoryListing> ListRemoteDirectoryAsync(string sessionId, string? path = null, CancellationToken cancellationToken = default);
    Task<FileTransferResult> UploadFileAsync(string sessionId, string localFilePath, string? remoteDirectory = null, CancellationToken cancellationToken = default);
    Task<FileTransferResult> UploadFileAsync(string sessionId, string localFilePath, FileUploadOptions options, CancellationToken cancellationToken = default);
    Task<FileTransferResult> DownloadFileAsync(string sessionId, string remoteFilePath, string localDestinationPath, CancellationToken cancellationToken = default);
    Task CancelFileTransferAsync(string sessionId, string transferId, CancellationToken cancellationToken = default);
    IReadOnlyList<MonitorInfo> GetSessionMonitors(string sessionId);
    Task DisconnectAsync(string sessionId, CancellationToken cancellationToken = default);
    Task DisconnectAllAsync(CancellationToken cancellationToken = default);
}
