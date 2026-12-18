using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Validation;
using RemoteDesk.Network.Security;
using RemoteDesk.Network.Transport;

namespace RemoteDesk.Viewer;

public sealed class ViewerSessionManager : IViewerSessionManager, IAsyncDisposable
{
    private readonly RemoteDeskOptions _options;
    private readonly INetworkInterfaceService _networkService;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IConnectionHistoryRepository _historyRepository;
    private readonly IActivityLogRepository? _activityLogRepository;
    private readonly ILogger<ViewerSessionManager> _logger;
    private readonly ConcurrentDictionary<string, ViewerSessionConnection> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FileTransferProgressInfo> _transfers = new(StringComparer.Ordinal);

    public ViewerSessionManager(
        RemoteDeskOptions options,
        INetworkInterfaceService networkService,
        IDeviceRepository deviceRepository,
        IConnectionHistoryRepository historyRepository,
        ILogger<ViewerSessionManager> logger,
        IActivityLogRepository? activityLogRepository = null)
    {
        _options = options;
        _networkService = networkService;
        _deviceRepository = deviceRepository;
        _historyRepository = historyRepository;
        _activityLogRepository = activityLogRepository;
        _logger = logger;
    }

    public IReadOnlyList<ActiveSessionInfo> ActiveSessions =>
        _sessions.Values.Select(s => s.ToSessionInfo()).OrderByDescending(s => s.ConnectedAtUtc).ToList();

    public int ActiveSessionCount => _sessions.Count;

    public IReadOnlyList<FileTransferProgressInfo> FileTransfers => _transfers.Values.ToList();

    public event EventHandler? ActiveSessionsChanged;
    public event EventHandler<SessionDisconnectedEventArgs>? SessionDisconnected;
    public event EventHandler<SessionVideoFrameEventArgs>? VideoFrameReceived;
    public event EventHandler<SessionMonitorsEventArgs>? MonitorListReceived;
    public event EventHandler<FileTransferProgressInfo>? FileTransferUpdated;
    public event EventHandler<SessionClipboardEventArgs>? ClipboardUpdated;

    public async Task<ConnectionAttemptResult> ConnectAsync(
        string targetEndpoint,
        string? deviceName = null,
        string? accessPassword = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var validation = IpAddressValidator.ParseAndValidate(targetEndpoint, _options.TcpControlPort);
        if (!validation.IsValid || string.IsNullOrWhiteSpace(validation.NormalizedIp))
        {
            _logger.LogWarning("Rejected invalid remote target '{Target}': {Error}", targetEndpoint, validation.ErrorMessage);
            return new ConnectionAttemptResult(false, validation.ErrorMessage ?? "Alamat IP tidak valid.");
        }

        var targetIp = validation.NormalizedIp;
        var targetPort = validation.Port;

        if (!validation.IsPrivateOrLoopbackLan)
        {
            _logger.LogWarning("Rejected non-LAN IP address {Ip}", targetIp);
            return new ConnectionAttemptResult(
                false,
                $"Alamat {targetIp} bukan IP jaringan lokal (RFC1918). LDR (Local Device Remote) hanya mengizinkan koneksi intranet lokal.");
        }

        var localIps = _networkService.GetActiveLanAdapters().Select(a => a.IpAddress).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var isSelfIp = localIps.Contains(targetIp) || targetIp == "127.0.0.1";
        if (isSelfIp && !_options.AllowLoopbackConnections)
        {
            _logger.LogWarning("Blocked self-remote attempt to local IP {Ip}", targetIp);
            return new ConnectionAttemptResult(
                false,
                $"IP {targetIp} adalah alamat komputer ini sendiri. Masukkan IP komputer LAN tujuan lain.");
        }

        var existing = _sessions.Values.FirstOrDefault(s =>
            string.Equals(s.RemoteIpAddress, targetIp, StringComparison.OrdinalIgnoreCase) && s.RemotePort == targetPort);
        if (existing is not null)
        {
            if (existing.IsClosed)
            {
                _sessions.TryRemove(existing.SessionId, out _);
                await existing.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                return new ConnectionAttemptResult(
                    true,
                    $"Sudah terhubung ke {existing.RemoteDeviceName} ({targetIp}:{targetPort}).",
                    existing.ToSessionInfo());
            }
        }

        TcpClient? tcpClient = null;
        FrameStream? frameStream = null;
        var startedAtUtc = DateTimeOffset.UtcNow;

        try
        {
            tcpClient = new TcpClient(AddressFamily.InterNetwork)
            {
                NoDelay = true
            };

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(_options.ConnectTimeout);

            _logger.LogInformation("Connecting via TLS 1.3 over TCP to {Ip}:{Port}...", targetIp, targetPort);
            await tcpClient.ConnectAsync(targetIp, targetPort, connectCts.Token).ConfigureAwait(false);

            // Check existing TOFU pinned certificate fingerprint in SQLite
            var existingDevice = await _deviceRepository.GetByIpAsync(targetIp, cancellationToken).ConfigureAwait(false);
            var pinnedFingerprint = existingDevice?.CertFingerprint;

            var tlsResult = await TlsTransportHelper.UpgradeClientAsync(
                tcpClient.GetStream(),
                targetIp,
                pinnedFingerprint,
                connectCts.Token).ConfigureAwait(false);

            var tlsLabel = tlsResult.NegotiatedProtocol switch
            {
                SslProtocols.Tls13 => "TLS 1.3",
                SslProtocols.Tls12 => "TLS 1.2",
                _ => tlsResult.NegotiatedProtocol.ToString()
            };

            frameStream = new FrameStream(tlsResult.Stream);

            // Send Hello handshake (inside encrypted TLS tunnel)
            var helloPayload = TransportPayloadSerializer.SerializeJson(new SessionHelloPayload
            {
                ViewerNodeId = Environment.MachineName,
                ViewerDeviceName = string.IsNullOrWhiteSpace(_options.DeviceName) ? Environment.MachineName : _options.DeviceName.Trim(),
                ViewerUserName = Environment.UserName,
                AccessPassword = string.IsNullOrWhiteSpace(accessPassword) ? null : accessPassword
            });

            var approvalWait = _options.HostApprovalTimeout + TimeSpan.FromSeconds(5);
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeCts.CancelAfter(approvalWait);

            await frameStream.WriteFrameAsync(FrameType.Hello, helloPayload, handshakeCts.Token).ConfigureAwait(false);

            var ackFrame = await frameStream.ReadFrameAsync(handshakeCts.Token).ConfigureAwait(false);
            if (ackFrame is null || ackFrame.Type != FrameType.HelloAck)
            {
                await CleanupFailedConnectionAsync(frameStream, tcpClient).ConfigureAwait(false);
                return new ConnectionAttemptResult(false, $"Komputer {targetIp}:{targetPort} menutup koneksi sebelum handshake selesai.");
            }

            var ack = TransportPayloadSerializer.DeserializeJson<SessionHelloAckPayload>(ackFrame.Payload);
            if (ack is null)
            {
                await CleanupFailedConnectionAsync(frameStream, tcpClient).ConfigureAwait(false);
                return new ConnectionAttemptResult(false, "Respons handshake dari Host tidak dikenali.");
            }

            if (!ack.Accepted)
            {
                var rejectReason = string.IsNullOrWhiteSpace(ack.RejectReason)
                    ? "Koneksi ditolak oleh Host."
                    : ack.RejectReason;

                await RecordFailedAttemptAsync(deviceName ?? targetIp, targetIp, startedAtUtc, SessionEndStatus.Rejected, rejectReason).ConfigureAwait(false);
                await CleanupFailedConnectionAsync(frameStream, tcpClient).ConfigureAwait(false);
                _logger.LogWarning("Connection to {Ip}:{Port} rejected: {Reason}", targetIp, targetPort, rejectReason);
                return new ConnectionAttemptResult(false, rejectReason);
            }

            var resolvedName = string.IsNullOrWhiteSpace(ack.HostDeviceName) ? (deviceName ?? targetIp) : ack.HostDeviceName.Trim();
            var sessionId = string.IsNullOrWhiteSpace(ack.SessionId) ? Guid.NewGuid().ToString("N") : ack.SessionId;
            var historyRecordId = Guid.NewGuid().ToString("N");
            var resolvedAuth = string.IsNullOrWhiteSpace(ack.AuthMethod) ? "Host Approval" : ack.AuthMethod;

            var session = new ViewerSessionConnection(
                sessionId,
                historyRecordId,
                resolvedName,
                ack.HostUserName ?? string.Empty,
                targetIp,
                targetPort,
                tlsLabel,
                resolvedAuth,
                tcpClient,
                frameStream,
                _options,
                _logger,
                onUpdated: _ => ActiveSessionsChanged?.Invoke(this, EventArgs.Empty),
                onVideoFrame: args => VideoFrameReceived?.Invoke(this, args),
                onMonitorsReceived: args => MonitorListReceived?.Invoke(this, args),
                onFileTransferUpdated: info =>
                {
                    _transfers[info.TransferId] = info;
                    FileTransferUpdated?.Invoke(this, info);
                },
                onClipboardUpdated: args => ClipboardUpdated?.Invoke(this, args),
                onClosed: OnSessionClosedAsync);

            _sessions[sessionId] = session;

            // Persist device status, pinned TOFU TLS fingerprint & history
            try
            {
                await _deviceRepository.UpsertAsync(new DeviceInfo
                {
                    DeviceName = resolvedName,
                    IpAddress = targetIp,
                    Port = targetPort,
                    OsVersion = string.IsNullOrWhiteSpace(ack.OsVersion) ? "Windows" : ack.OsVersion,
                    Status = DeviceStatus.Connected,
                    LastSeenUtc = DateTimeOffset.UtcNow,
                    CertFingerprint = tlsResult.RemoteCertificateFingerprint
                }, cancellationToken).ConfigureAwait(false);

                await _historyRepository.AddAsync(new ConnectionRecord
                {
                    Id = historyRecordId,
                    RemoteDeviceName = resolvedName,
                    RemoteIpAddress = targetIp,
                    LocalUser = Environment.UserName,
                    Direction = SessionDirection.OutgoingViewer,
                    StartedAtUtc = session.ConnectedAtUtc,
                    Status = SessionEndStatus.Active,
                    Notes = $"{tlsLabel} • {resolvedAuth} • Host: {ack.HostUserName}"
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unable to persist connection record/device state for {Ip}", targetIp);
            }

            session.StartBackgroundLoops();

            _logger.LogInformation(
                "Connected to Host {Device} ({Ip}:{Port}, SessionId={SessionId}, {Tls}, {Auth})",
                resolvedName,
                targetIp,
                targetPort,
                sessionId,
                tlsLabel,
                resolvedAuth);

            await LogActivityAsync(
                ActivityCategory.Session,
                ActivitySeverity.Info,
                targetIp,
                $"Terhubung ke {resolvedName}",
                $"{tlsLabel} • {resolvedAuth}").ConfigureAwait(false);

            ActiveSessionsChanged?.Invoke(this, EventArgs.Empty);

            return new ConnectionAttemptResult(
                true,
                $"Terhubung aman ({tlsLabel}) ke {resolvedName} ({targetIp}:{targetPort}).",
                session.ToSessionInfo());
        }
        catch (TlsCertificateMismatchException ex)
        {
            await CleanupFailedConnectionAsync(frameStream, tcpClient).ConfigureAwait(false);
            await RecordFailedAttemptAsync(deviceName ?? targetIp, targetIp, startedAtUtc, SessionEndStatus.Rejected, ex.Message).ConfigureAwait(false);
            await LogActivityAsync(ActivityCategory.Security, ActivitySeverity.Error, targetIp, "Koneksi diblokir — sertifikat TLS berubah", ex.Message).ConfigureAwait(false);
            _logger.LogWarning(ex, "TLS TOFU certificate mismatch for {Ip}:{Port}", targetIp, targetPort);
            return new ConnectionAttemptResult(
                false,
                ex.Message,
                RequiresCertificateTrustConfirmation: true,
                TargetIpAddress: targetIp,
                ExpectedCertFingerprint: ex.ExpectedFingerprint,
                ObservedCertFingerprint: ex.ObservedFingerprint);
        }
        catch (AuthenticationException ex)
        {
            await CleanupFailedConnectionAsync(frameStream, tcpClient).ConfigureAwait(false);
            await RecordFailedAttemptAsync(deviceName ?? targetIp, targetIp, startedAtUtc, SessionEndStatus.Rejected, ex.Message).ConfigureAwait(false);
            await LogActivityAsync(ActivityCategory.Security, ActivitySeverity.Error, targetIp, "Koneksi diblokir — verifikasi TLS gagal", ex.Message).ConfigureAwait(false);
            _logger.LogWarning(ex, "TLS authentication/pinning failed for {Ip}:{Port}", targetIp, targetPort);
            return new ConnectionAttemptResult(false, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await CleanupFailedConnectionAsync(frameStream, tcpClient).ConfigureAwait(false);
            var msg = $"Koneksi ke {targetIp}:{targetPort} timeout setelah {_options.ConnectTimeout.TotalSeconds:0} detik. Pastikan Host aktif dan firewall mengizinkan port TCP {targetPort}.";
            await RecordFailedAttemptAsync(deviceName ?? targetIp, targetIp, startedAtUtc, SessionEndStatus.Failed, "Timeout").ConfigureAwait(false);
            _logger.LogWarning("TCP connect timeout to {Ip}:{Port}", targetIp, targetPort);
            return new ConnectionAttemptResult(false, msg);
        }
        catch (SocketException ex)
        {
            await CleanupFailedConnectionAsync(frameStream, tcpClient).ConfigureAwait(false);
            var msg = ex.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => $"Koneksi ke {targetIp}:{targetPort} ditolak. Pastikan LDR (Local Device Remote) sedang berjalan di komputer tujuan.",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable => $"Komputer {targetIp} tidak dapat dijangkau di jaringan LAN.",
                SocketError.TimedOut => $"Koneksi ke {targetIp}:{targetPort} timeout. Periksa koneksi LAN dan Windows Firewall.",
                _ => $"Gagal terhubung ke {targetIp}:{targetPort}: {ex.Message}"
            };

            await RecordFailedAttemptAsync(deviceName ?? targetIp, targetIp, startedAtUtc, SessionEndStatus.Failed, ex.SocketErrorCode.ToString()).ConfigureAwait(false);
            _logger.LogWarning(ex, "Socket error connecting to {Ip}:{Port}", targetIp, targetPort);
            return new ConnectionAttemptResult(false, msg);
        }
        catch (Exception ex)
        {
            await CleanupFailedConnectionAsync(frameStream, tcpClient).ConfigureAwait(false);
            await RecordFailedAttemptAsync(deviceName ?? targetIp, targetIp, startedAtUtc, SessionEndStatus.Failed, ex.Message).ConfigureAwait(false);
            _logger.LogError(ex, "Unexpected error connecting to {Ip}:{Port}", targetIp, targetPort);
            return new ConnectionAttemptResult(false, $"Gagal terhubung ke {targetIp}:{targetPort}: {ex.Message}");
        }
    }

    public async Task TrustCertificateAsync(string targetIp, string newFingerprint, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetIp) || string.IsNullOrWhiteSpace(newFingerprint))
        {
            return;
        }

        var existing = await _deviceRepository.GetByIpAsync(targetIp, cancellationToken).ConfigureAwait(false);
        var updated = new DeviceInfo
        {
            Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
            DeviceName = existing?.DeviceName ?? targetIp,
            IpAddress = targetIp.Trim(),
            Port = existing?.Port ?? _options.TcpControlPort,
            OsVersion = existing?.OsVersion ?? "Windows",
            Status = existing?.Status ?? DeviceStatus.Online,
            IsFavorite = existing?.IsFavorite ?? false,
            IsManuallyAdded = existing?.IsManuallyAdded ?? false,
            LastSeenUtc = DateTimeOffset.UtcNow,
            LatencyMs = existing?.LatencyMs,
            CertFingerprint = newFingerprint.Trim()
        };

        await _deviceRepository.UpsertAsync(updated, cancellationToken).ConfigureAwait(false);
        await LogActivityAsync(
            ActivityCategory.Security,
            ActivitySeverity.Warning,
            targetIp,
            "Sertifikat TLS baru dipercaya oleh pengguna",
            $"Fingerprint baru: {newFingerprint}").ConfigureAwait(false);
        _logger.LogWarning("User explicitly trusted updated TLS certificate for {Ip} (Fingerprint={Fingerprint})", targetIp, newFingerprint);
    }

    public async Task UpdateStreamConfigAsync(
        string sessionId,
        VideoQualityPreset quality,
        int monitorIndex,
        bool requestKeyFrame = false,
        bool requestMonitorRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            await session.SendStreamConfigAsync(quality, monitorIndex, requestKeyFrame, requestMonitorRefresh, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SetClipboardSyncEnabledAsync(
        string sessionId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            await session.SetClipboardSyncEnabledAsync(enabled, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SendClipboardTextAsync(
        string sessionId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            await session.SendClipboardTextAsync(text, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SendInputEventAsync(
        string sessionId,
        RemoteInputEvent inputEvent,
        CancellationToken cancellationToken = default)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            await session.SendInputEventAsync(inputEvent, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<RemoteDirectoryListing> ListRemoteDirectoryAsync(
        string sessionId,
        string? path = null,
        CancellationToken cancellationToken = default)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            return session.ListRemoteDirectoryAsync(path, cancellationToken);
        }

        return Task.FromResult(new RemoteDirectoryListing(path ?? string.Empty, null, Array.Empty<RemoteFileEntry>(), "Sesi remote tidak aktif."));
    }

    public Task<FileTransferResult> UploadFileAsync(
        string sessionId,
        string localFilePath,
        string? remoteDirectory = null,
        CancellationToken cancellationToken = default) =>
        UploadFileAsync(sessionId, localFilePath, new FileUploadOptions(ExplicitRemoteDirectory: remoteDirectory), cancellationToken);

    public Task<FileTransferResult> UploadFileAsync(
        string sessionId,
        string localFilePath,
        FileUploadOptions options,
        CancellationToken cancellationToken = default)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            return session.UploadFileAsync(localFilePath, options, cancellationToken);
        }

        return Task.FromResult(new FileTransferResult(false, string.Empty, "Sesi remote tidak aktif."));
    }

    public Task<FileTransferResult> DownloadFileAsync(
        string sessionId,
        string remoteFilePath,
        string localDestinationPath,
        CancellationToken cancellationToken = default)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            return session.DownloadFileAsync(remoteFilePath, localDestinationPath, cancellationToken);
        }

        return Task.FromResult(new FileTransferResult(false, string.Empty, "Sesi remote tidak aktif."));
    }

    public Task CancelFileTransferAsync(
        string sessionId,
        string transferId,
        CancellationToken cancellationToken = default)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            return session.CancelFileTransferAsync(transferId, cancellationToken);
        }

        return Task.CompletedTask;
    }

    public IReadOnlyList<MonitorInfo> GetSessionMonitors(string sessionId)
    {
        return _sessions.TryGetValue(sessionId, out var session)
            ? session.Monitors
            : Array.Empty<MonitorInfo>();
    }

    public async Task DisconnectAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            await session.DisconnectGracefullyAsync("Sesi ditutup oleh Viewer.", cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task DisconnectAllAsync(CancellationToken cancellationToken = default)
    {
        var active = _sessions.Values.ToList();
        foreach (var session in active)
        {
            await session.DisconnectGracefullyAsync("Viewer memutus seluruh sesi aktif.", cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAllAsync().ConfigureAwait(false);
    }

    private async Task OnSessionClosedAsync(ViewerSessionConnection session, SessionEndStatus status, string reason)
    {
        _sessions.TryRemove(session.SessionId, out _);

        try
        {
            await _historyRepository.UpdateEndAsync(
                session.HistoryRecordId,
                DateTimeOffset.UtcNow,
                status,
                reason).ConfigureAwait(false);

            await _deviceRepository.SetStatusByIpAsync(
                session.RemoteIpAddress,
                status == SessionEndStatus.Completed ? DeviceStatus.Online : DeviceStatus.Offline,
                latencyMs: session.LatencyMs,
                lastSeenUtc: DateTimeOffset.UtcNow).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to update history/device status on close for session {SessionId}", session.SessionId);
        }

        _logger.LogInformation("Viewer session {SessionId} ({Ip}) closed ({Status}): {Reason}", session.SessionId, session.RemoteIpAddress, status, reason);
        ActiveSessionsChanged?.Invoke(this, EventArgs.Empty);
        SessionDisconnected?.Invoke(this, new SessionDisconnectedEventArgs(session.SessionId, session.RemoteDeviceName, session.RemoteIpAddress, reason));
    }

    private async Task RecordFailedAttemptAsync(
        string deviceName,
        string ip,
        DateTimeOffset startedAtUtc,
        SessionEndStatus status,
        string notes)
    {
        try
        {
            await _historyRepository.AddAsync(new ConnectionRecord
            {
                RemoteDeviceName = deviceName,
                RemoteIpAddress = ip,
                LocalUser = Environment.UserName,
                Direction = SessionDirection.OutgoingViewer,
                StartedAtUtc = startedAtUtc,
                EndedAtUtc = DateTimeOffset.UtcNow,
                Status = status,
                Notes = notes
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to record failed connection attempt.");
        }
    }

    private async Task LogActivityAsync(ActivityCategory category, ActivitySeverity severity, string remoteIp, string summary, string details)
    {
        if (_activityLogRepository is null)
        {
            return;
        }

        try
        {
            await _activityLogRepository.AddAsync(new ActivityLogEntry
            {
                Category = category,
                Severity = severity,
                Actor = Environment.UserName,
                RemoteIpAddress = remoteIp,
                Summary = summary,
                Details = details
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to persist viewer activity log.");
        }
    }

    private static async Task CleanupFailedConnectionAsync(FrameStream? frameStream, TcpClient? tcpClient)
    {
        if (frameStream is not null)
        {
            await frameStream.DisposeAsync().ConfigureAwait(false);
        }

        tcpClient?.Dispose();
    }
}
