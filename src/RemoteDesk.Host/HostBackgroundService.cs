using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Models;
using RemoteDesk.Host.Capture;
using RemoteDesk.Host.Clipboard;
using RemoteDesk.Host.FileTransfer;
using RemoteDesk.Host.Input;
using RemoteDesk.Host.Video;
using RemoteDesk.Network.Protocol;
using RemoteDesk.Network.Security;
using RemoteDesk.Network.Transport;

namespace RemoteDesk.Host;

public sealed class HostBackgroundService : IHostService, IHostedService, IAsyncDisposable
{
    private readonly RemoteDeskOptions _options;
    private readonly INetworkInterfaceService _networkService;
    private readonly IConnectionHistoryRepository _historyRepository;
    private readonly IScreenCaptureFactory _captureFactory;
    private readonly IInputInjector _inputInjector;
    private readonly INodeCertificateProvider _certificateProvider;
    private readonly IHostApprovalService _approvalService;
    private readonly IFileTransferApprovalService _fileTransferApprovalService;
    private readonly IActiveTargetDirectoryResolver _targetDirectoryResolver;
    private readonly IClipboardProvider _clipboardProvider;
    private readonly IActivityLogRepository? _activityLogRepository;
    private readonly ILogger<HostBackgroundService> _logger;
    private readonly IPAddress _bindAddress;

    private readonly ConcurrentDictionary<string, HostIncomingSession> _incomingSessions = new(StringComparer.Ordinal);
    private readonly object _stateLock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _listenerCts;
    private Task? _acceptLoopTask;
    private HostServiceState _state = HostServiceState.Stopped;
    private string _statusMessage = "Host belum aktif.";

    public HostBackgroundService(
        RemoteDeskOptions options,
        INetworkInterfaceService networkService,
        IConnectionHistoryRepository historyRepository,
        IScreenCaptureFactory captureFactory,
        IInputInjector inputInjector,
        INodeCertificateProvider certificateProvider,
        IHostApprovalService approvalService,
        IFileTransferApprovalService fileTransferApprovalService,
        ILogger<HostBackgroundService> logger,
        IPAddress? bindAddress = null,
        IActiveTargetDirectoryResolver? targetDirectoryResolver = null,
        IClipboardProvider? clipboardProvider = null,
        IActivityLogRepository? activityLogRepository = null)
    {
        _options = options;
        _networkService = networkService;
        _historyRepository = historyRepository;
        _captureFactory = captureFactory;
        _inputInjector = inputInjector;
        _certificateProvider = certificateProvider;
        _approvalService = approvalService;
        _fileTransferApprovalService = fileTransferApprovalService;
        _targetDirectoryResolver = targetDirectoryResolver ?? new DesktopFallbackDirectoryResolver();
        _clipboardProvider = clipboardProvider ?? new NoOpClipboardProvider();
        _activityLogRepository = activityLogRepository;
        _logger = logger;
        _bindAddress = bindAddress ?? IPAddress.Any;
    }

    public HostServiceState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public string StatusMessage
    {
        get
        {
            lock (_stateLock)
            {
                return _statusMessage;
            }
        }
    }

    public int ListeningPort { get; private set; }

    public int ActiveIncomingSessions => _incomingSessions.Count;

    public IReadOnlyList<ActiveSessionInfo> IncomingSessions =>
        _incomingSessions.Values.Select(s => s.ToSessionInfo()).OrderByDescending(s => s.ConnectedAtUtc).ToList();

    public event EventHandler<HostServiceState>? StateChanged;
    public event EventHandler? IncomingSessionsChanged;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.StartHostOnLaunch)
        {
            await StartHostAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await DisconnectAllIncomingAsync(cancellationToken).ConfigureAwait(false);

        if (_listenerCts is not null)
        {
            await _listenerCts.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            _listener?.Stop();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error while stopping Host TCP listener.");
        }

        if (_acceptLoopTask is not null)
        {
            try
            {
                await _acceptLoopTask.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Expected during shutdown
            }
        }

        _listener = null;
        _listenerCts?.Dispose();
        _listenerCts = null;
        ListeningPort = 0;

        SetState(HostServiceState.Stopped, "Layanan Host dihentikan.");
        _logger.LogInformation("RemoteDesk Host service stopped.");
    }

    public Task StartHostAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_stateLock)
        {
            if (_listener is not null && _state == HostServiceState.Ready)
            {
                return Task.CompletedTask;
            }

            if (_listener is null)
            {
                try
                {
                    var listener = new TcpListener(_bindAddress, _options.TcpControlPort);
                    listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    listener.Start(backlog: 32);

                    _listener = listener;
                    ListeningPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                    _listenerCts = new CancellationTokenSource();
                    _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_listenerCts.Token), _listenerCts.Token);
                }
                catch (Exception ex)
                {
                    _state = HostServiceState.Error;
                    _statusMessage = $"Gagal membuka port Host TCP {_options.TcpControlPort}: {ex.Message}";
                    _logger.LogError(ex, "Failed to start Host TCP listener on port {Port}", _options.TcpControlPort);
                    StateChanged?.Invoke(this, _state);
                    return Task.CompletedTask;
                }
            }
        }

        var localIp = _networkService.GetPrimaryLocalIpAddress();
        // Pre-warm offline TLS identity certificate on startup
        var cert = _certificateProvider.GetOrCreateServerCertificate();
        var fp = NodeCertificateProvider.FormatFingerprint(cert);

        SetState(
            HostServiceState.Ready,
            $"Host aktif (TLS 1.3) di {localIp}:{ListeningPort}");

        _logger.LogInformation(
            "RemoteDesk Host TLS listener ready on {BindAddress}:{ControlPort} (LAN IP {LocalIp}, Discovery UDP {DiscoveryPort}, Cert={Fingerprint})",
            _bindAddress,
            ListeningPort,
            localIp,
            _options.UdpDiscoveryPort,
            fp);

        return Task.CompletedTask;
    }

    public Task PauseHostAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SetState(HostServiceState.Paused, "Host dijeda — koneksi masuk baru akan ditolak.");
        _logger.LogInformation("RemoteDesk Host service paused by local user.");
        return Task.CompletedTask;
    }

    public Task ResumeHostAsync(CancellationToken cancellationToken = default)
    {
        return StartHostAsync(cancellationToken);
    }

    public async Task DisconnectIncomingSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (_incomingSessions.TryRemove(sessionId, out var session))
        {
            await session.RequestDisconnectAsync("Sesi diputus oleh pengguna Host.", cancellationToken).ConfigureAwait(false);
            await RecordSessionEndAsync(session, SessionEndStatus.Completed, "Diputus oleh Host").ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);
            _logger.LogInformation("Host terminated incoming session {SessionId} ({Ip})", sessionId, session.RemoteIpAddress);
            IncomingSessionsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task DisconnectAllIncomingAsync(CancellationToken cancellationToken = default)
    {
        var sessions = _incomingSessions.Values.ToList();
        if (sessions.Count == 0)
        {
            return;
        }

        foreach (var session in sessions)
        {
            if (_incomingSessions.TryRemove(session.SessionId, out _))
            {
                await session.RequestDisconnectAsync("Host mengakhiri seluruh sesi masuk.", cancellationToken).ConfigureAwait(false);
                await RecordSessionEndAsync(session, SessionEndStatus.Completed, "Host memutus semua sesi").ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        _logger.LogInformation("Host disconnected {Count} incoming session(s).", sessions.Count);
        IncomingSessionsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var listener = _listener;
            if (listener is null)
            {
                break;
            }

            try
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, cancellationToken), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex) when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Host TCP accept loop closed.");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Transient error accepting incoming TCP connection.");
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serviceToken)
    {
        client.NoDelay = true;
        var remoteEndpoint = client.Client.RemoteEndPoint as IPEndPoint;
        var remoteIp = remoteEndpoint?.Address.MapToIPv4().ToString() ?? "unknown";
        var remotePort = remoteEndpoint?.Port ?? 0;

        FrameStream? frameStream = null;
        HostIncomingSession? activeSession = null;
        var endStatus = SessionEndStatus.Completed;
        var endNote = "Sesi selesai normal";

        try
        {
            // Step 1: Upgrade raw TCP connection to TLS 1.3 (or TLS 1.2 fallback)
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(8));

            var serverCert = _certificateProvider.GetOrCreateServerCertificate();
            var tlsResult = await TlsTransportHelper.UpgradeServerAsync(client.GetStream(), serverCert, handshakeCts.Token).ConfigureAwait(false);
            var tlsLabel = FormatTlsProtocol(tlsResult.NegotiatedProtocol);
            var certFingerprint = NodeCertificateProvider.FormatFingerprint(serverCert);

            frameStream = new FrameStream(tlsResult.Stream);

            // Step 2: Read Hello handshake over encrypted TLS channel
            var helloFrame = await frameStream.ReadFrameAsync(handshakeCts.Token).ConfigureAwait(false);
            if (helloFrame is null || helloFrame.Type != FrameType.Hello)
            {
                await SendRejectAckAsync(frameStream, "Handshake protokol tidak valid.", serviceToken).ConfigureAwait(false);
                return;
            }

            var hello = TransportPayloadSerializer.DeserializeJson<SessionHelloPayload>(helloFrame.Payload);
            if (hello is null
                || !string.Equals(hello.Magic, ProtocolConstants.ApplicationProtocol, StringComparison.Ordinal)
                || hello.ProtocolVersion != ProtocolConstants.ProtocolVersion)
            {
                await SendRejectAckAsync(frameStream, "Versi protokol LDR (Local Device Remote) tidak kompatibel.", serviceToken).ConfigureAwait(false);
                return;
            }

            var viewerName = string.IsNullOrWhiteSpace(hello.ViewerDeviceName) ? remoteIp : hello.ViewerDeviceName.Trim();
            var viewerUser = hello.ViewerUserName ?? string.Empty;

            // Step 3: Check if Host is accepting connections
            if (State != HostServiceState.Ready)
            {
                await RecordRejectedAttemptAsync(viewerName, remoteIp, viewerUser, "Host sedang dijeda", serviceToken).ConfigureAwait(false);
                await SendRejectAckAsync(frameStream, "Host sedang dijeda dan tidak menerima koneksi masuk.", serviceToken).ConfigureAwait(false);
                _logger.LogInformation("Rejected incoming connection from {Device} ({Ip}): Host is {State}", viewerName, remoteIp, State);
                return;
            }

            // Step 4: Authenticate via Unattended Password (optional admin feature) OR interactive Host Approval
            string authMethod;
            if (!string.IsNullOrWhiteSpace(hello.AccessPassword))
            {
                if (!_options.EnableUnattendedAccess || string.IsNullOrWhiteSpace(_options.UnattendedPasswordHash))
                {
                    await RecordRejectedAttemptAsync(viewerName, remoteIp, viewerUser, "Unattended Access tidak diaktifkan", serviceToken).ConfigureAwait(false);
                    await SendRejectAckAsync(frameStream, "Unattended Access tidak diaktifkan pada komputer Host ini.", serviceToken).ConfigureAwait(false);
                    _logger.LogWarning("Rejected unattended access attempt from {Device} ({Ip}): feature disabled.", viewerName, remoteIp);
                    return;
                }

                if (!PasswordHasher.VerifyPassword(hello.AccessPassword, _options.UnattendedPasswordHash))
                {
                    await RecordRejectedAttemptAsync(viewerName, remoteIp, viewerUser, "Password Unattended salah", serviceToken).ConfigureAwait(false);
                    await SendRejectAckAsync(frameStream, "Password Unattended Access tidak valid.", serviceToken).ConfigureAwait(false);
                    _logger.LogWarning("Rejected invalid unattended password from {Device} ({Ip}).", viewerName, remoteIp);
                    return;
                }

                authMethod = "Unattended Password";
                _logger.LogInformation("Authenticated incoming session from {Device} ({Ip}) via Unattended Password ({Tls}).", viewerName, remoteIp, tlsLabel);
            }
            else if (_options.RequireHostApproval)
            {
                var approvalTimeout = _options.HostApprovalTimeout > TimeSpan.FromSeconds(2)
                    ? _options.HostApprovalTimeout
                    : TimeSpan.FromSeconds(30);

                using var approvalCts = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
                approvalCts.CancelAfter(approvalTimeout);

                HostApprovalDecision decision;
                try
                {
                    decision = await _approvalService.RequestApprovalAsync(
                        new HostApprovalRequest(viewerName, viewerUser, remoteIp, tlsLabel, approvalTimeout),
                        approvalCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!serviceToken.IsCancellationRequested)
                {
                    decision = new HostApprovalDecision(false, "Permintaan persetujuan Host habis waktu (timeout).");
                }

                if (!decision.Approved)
                {
                    var rejectReason = string.IsNullOrWhiteSpace(decision.Reason)
                        ? "Permintaan remote ditolak oleh pengguna Host."
                        : decision.Reason;

                    await RecordRejectedAttemptAsync(viewerName, remoteIp, viewerUser, rejectReason, serviceToken).ConfigureAwait(false);
                    await SendRejectAckAsync(frameStream, rejectReason, serviceToken).ConfigureAwait(false);
                    _logger.LogInformation("Host rejected incoming session from {Device} ({Ip}): {Reason}", viewerName, remoteIp, rejectReason);
                    return;
                }

                authMethod = "Host Approval";
            }
            else
            {
                authMethod = "Direct LAN";
            }

            // Step 5: Replace any stale/orphaned incoming session from the same Viewer IP before starting a new capture pipeline
            var staleSameIpSessions = _incomingSessions.Values
                .Where(s => string.Equals(s.RemoteIpAddress, remoteIp, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var stale in staleSameIpSessions)
            {
                if (_incomingSessions.TryRemove(stale.SessionId, out _))
                {
                    _logger.LogInformation("Closing previous session {OldSessionId} from {RemoteIp} before starting fresh session.", stale.SessionId, remoteIp);
                    await stale.RequestDisconnectAsync("Digantikan oleh koneksi baru dari Viewer yang sama.", serviceToken).ConfigureAwait(false);
                    await RecordSessionEndAsync(stale, SessionEndStatus.Completed, "Digantikan koneksi baru").ConfigureAwait(false);
                    await stale.DisposeAsync().ConfigureAwait(false);
                }
            }

            // Step 5b: Accept and register incoming session
            var sessionId = Guid.NewGuid().ToString("N");
            var historyRecordId = Guid.NewGuid().ToString("N");

            var ackPayload = TransportPayloadSerializer.SerializeJson(new SessionHelloAckPayload
            {
                Accepted = true,
                SessionId = sessionId,
                HostDeviceName = string.IsNullOrWhiteSpace(_options.DeviceName) ? Environment.MachineName : _options.DeviceName.Trim(),
                HostUserName = Environment.UserName,
                OsVersion = GetFriendlyOsVersion(),
                TlsProtocol = tlsLabel,
                HostCertFingerprint = certFingerprint,
                AuthMethod = authMethod
            });

            await frameStream.WriteFrameAsync(FrameType.HelloAck, ackPayload, serviceToken).ConfigureAwait(false);

            var videoPipeline = new HostVideoStreamPipeline(_captureFactory, frameStream, _logger);
            var fileHandler = new HostFileTransferHandler(
                frameStream,
                _fileTransferApprovalService,
                _targetDirectoryResolver,
                () => videoPipeline.ActiveMonitor,
                viewerName,
                viewerUser,
                remoteIp,
                _logger);
            var clipboardSync = new HostClipboardSyncService(_options, _clipboardProvider, frameStream, _logger);

            activeSession = new HostIncomingSession(
                sessionId,
                historyRecordId,
                viewerName,
                viewerUser,
                remoteIp,
                remotePort,
                tlsLabel,
                authMethod,
                client,
                frameStream,
                videoPipeline,
                fileHandler,
                clipboardSync);

            _incomingSessions[sessionId] = activeSession;

            try
            {
                await _historyRepository.AddAsync(new ConnectionRecord
                {
                    Id = historyRecordId,
                    RemoteDeviceName = activeSession.RemoteDeviceName,
                    RemoteIpAddress = remoteIp,
                    LocalUser = Environment.UserName,
                    Direction = SessionDirection.IncomingHost,
                    StartedAtUtc = activeSession.ConnectedAtUtc,
                    Status = SessionEndStatus.Active,
                    Notes = $"{tlsLabel} • {authMethod} • Viewer: {activeSession.RemoteUserName}"
                }, serviceToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unable to persist incoming session start history.");
            }

            _logger.LogInformation(
                "Host accepted incoming session {SessionId} from {ViewerDevice} ({RemoteIp}) [{Tls} / {Auth}]",
                sessionId,
                activeSession.RemoteDeviceName,
                remoteIp,
                tlsLabel,
                authMethod);

            await LogActivityAsync(
                ActivityCategory.Session,
                ActivitySeverity.Info,
                activeSession.RemoteUserName,
                remoteIp,
                $"Sesi masuk diterima dari {activeSession.RemoteDeviceName}",
                $"{tlsLabel} • {authMethod}",
                serviceToken).ConfigureAwait(false);

            IncomingSessionsChanged?.Invoke(this, EventArgs.Empty);

            // Step 4: Start WGC -> H.264 streaming pipeline, clipboard sync, and session read loop
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(serviceToken, activeSession.CancellationToken);
            activeSession.VideoPipeline.StreamWriteFailed += (_, _) =>
            {
                try { linkedCts.Cancel(); } catch { }
            };
            await activeSession.VideoPipeline.StartAsync(linkedCts.Token).ConfigureAwait(false);
            await activeSession.ClipboardSyncService.StartAsync(linkedCts.Token).ConfigureAwait(false);

            while (!linkedCts.Token.IsCancellationRequested)
            {
                using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);
                readTimeoutCts.CancelAfter(_options.SessionHeartbeatTimeout);

                ProtocolFrame? frame;
                try
                {
                    frame = await frameStream.ReadFrameAsync(readTimeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!linkedCts.Token.IsCancellationRequested)
                {
                    endStatus = SessionEndStatus.Disconnected;
                    endNote = "Timeout heartbeat dari Viewer";
                    _logger.LogWarning("Incoming session {SessionId} timed out after {Timeout}s.", sessionId, _options.SessionHeartbeatTimeout.TotalSeconds);
                    break;
                }

                if (frame is null)
                {
                    endStatus = SessionEndStatus.Disconnected;
                    endNote = "Koneksi ditutup oleh Viewer";
                    break;
                }

                activeSession.LastActivityUtc = DateTimeOffset.UtcNow;

                switch (frame.Type)
                {
                    case FrameType.Ping:
                        await frameStream.WriteFrameAsync(FrameType.Pong, frame.Payload, linkedCts.Token).ConfigureAwait(false);
                        break;

                    case FrameType.Pong:
                        if (TransportPayloadSerializer.TryReadTimestamp(frame.Payload, out var sentMs))
                        {
                            var rtt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sentMs;
                            if (rtt is >= 0 and <= 10_000)
                            {
                                activeSession.LatencyMs = (int)rtt;
                                IncomingSessionsChanged?.Invoke(this, EventArgs.Empty);
                            }
                        }
                        break;

                    case FrameType.StreamConfig:
                        var streamCfg = TransportPayloadSerializer.DeserializeJson<StreamConfigPayload>(frame.Payload);
                        if (streamCfg is not null)
                        {
                            await activeSession.VideoPipeline.ApplyConfigAsync(streamCfg, linkedCts.Token).ConfigureAwait(false);
                        }
                        break;

                    case FrameType.InputEvent:
                        if (InputEventSerializer.TryDeserialize(frame.Payload, out var inputEv))
                        {
                            _inputInjector.Inject(in inputEv, activeSession.VideoPipeline.ActiveMonitor);
                        }
                        break;

                    case FrameType.FileControl:
                        var fileCtrl = TransportPayloadSerializer.DeserializeJson<FileControlMessage>(frame.Payload);
                        if (fileCtrl is not null)
                        {
                            await activeSession.FileTransferHandler.HandleControlAsync(fileCtrl, linkedCts.Token).ConfigureAwait(false);
                        }
                        break;

                    case FrameType.FileChunk:
                        if (FileChunkSerializer.TryDeserialize(frame.Payload, out var fileChunk))
                        {
                            await activeSession.FileTransferHandler.HandleChunkAsync(fileChunk, linkedCts.Token).ConfigureAwait(false);
                        }
                        break;

                    case FrameType.ClipboardText:
                        var clipPayload = TransportPayloadSerializer.DeserializeJson<ClipboardSyncPayload>(frame.Payload);
                        if (clipPayload is not null)
                        {
                            await activeSession.ClipboardSyncService.HandleIncomingAsync(clipPayload, linkedCts.Token).ConfigureAwait(false);
                        }
                        break;

                    case FrameType.Disconnect:
                        var disc = TransportPayloadSerializer.DeserializeJson<DisconnectPayload>(frame.Payload);
                        endStatus = SessionEndStatus.Completed;
                        endNote = string.IsNullOrWhiteSpace(disc?.Reason) ? "Diputus oleh Viewer" : disc.Reason;
                        _logger.LogInformation("Viewer disconnected session {SessionId}: {Reason}", sessionId, endNote);
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            endStatus = SessionEndStatus.Completed;
        }
        catch (AuthenticationException ex)
        {
            _logger.LogWarning(ex, "TLS authentication failed for incoming connection from {RemoteIp}", remoteIp);
        }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException)
        {
            endStatus = SessionEndStatus.Disconnected;
            endNote = $"Koneksi terputus: {ex.Message}";
            _logger.LogInformation("Incoming session from {RemoteIp} closed unexpectedly: {Message}", remoteIp, ex.Message);
        }
        catch (Exception ex)
        {
            endStatus = SessionEndStatus.Failed;
            endNote = ex.Message;
            _logger.LogError(ex, "Unexpected error in Host incoming session from {RemoteIp}", remoteIp);
        }
        finally
        {
            if (activeSession is not null)
            {
                _inputInjector.ReleaseAllHeldInputs();
                if (_incomingSessions.TryRemove(activeSession.SessionId, out _))
                {
                    await RecordSessionEndAsync(activeSession, endStatus, endNote).ConfigureAwait(false);
                    IncomingSessionsChanged?.Invoke(this, EventArgs.Empty);
                }

                await activeSession.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                if (frameStream is not null)
                {
                    await frameStream.DisposeAsync().ConfigureAwait(false);
                }
                client.Dispose();
            }
        }
    }

    private async Task RecordRejectedAttemptAsync(string viewerName, string remoteIp, string viewerUser, string reason, CancellationToken ct)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            await _historyRepository.AddAsync(new ConnectionRecord
            {
                RemoteDeviceName = viewerName,
                RemoteIpAddress = remoteIp,
                LocalUser = Environment.UserName,
                Direction = SessionDirection.IncomingHost,
                StartedAtUtc = now,
                EndedAtUtc = now,
                Status = SessionEndStatus.Rejected,
                Notes = $"{reason} (Viewer: {viewerUser})"
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to record rejected incoming attempt.");
        }

        await LogActivityAsync(
            ActivityCategory.Security,
            ActivitySeverity.Warning,
            viewerUser,
            remoteIp,
            $"Koneksi masuk dari {viewerName} ditolak",
            reason,
            ct).ConfigureAwait(false);
    }

    private async Task LogActivityAsync(
        ActivityCategory category,
        ActivitySeverity severity,
        string actor,
        string remoteIp,
        string summary,
        string details,
        CancellationToken ct = default)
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
                Actor = string.IsNullOrWhiteSpace(actor) ? Environment.UserName : actor,
                RemoteIpAddress = remoteIp,
                Summary = summary,
                Details = details
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to persist activity log entry.");
        }
    }

    private static string FormatTlsProtocol(SslProtocols protocol) => protocol switch
    {
        SslProtocols.Tls13 => "TLS 1.3",
        SslProtocols.Tls12 => "TLS 1.2",
        _ => protocol.ToString()
    };

    private async Task RecordSessionEndAsync(HostIncomingSession session, SessionEndStatus status, string notes)
    {
        try
        {
            await _historyRepository.UpdateEndAsync(
                session.HistoryRecordId,
                DateTimeOffset.UtcNow,
                status,
                notes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to update incoming session end history for {SessionId}", session.SessionId);
        }
    }

    private static async Task SendRejectAckAsync(FrameStream frameStream, string reason, CancellationToken cancellationToken)
    {
        try
        {
            var payload = TransportPayloadSerializer.SerializeJson(new SessionHelloAckPayload
            {
                Accepted = false,
                RejectReason = reason
            });
            await frameStream.WriteFrameAsync(FrameType.HelloAck, payload, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Best effort
        }
    }

    private void SetState(HostServiceState newState, string message)
    {
        lock (_stateLock)
        {
            _state = newState;
            _statusMessage = message;
        }

        StateChanged?.Invoke(this, newState);
    }

    private static string GetFriendlyOsVersion()
    {
        if (OperatingSystem.IsWindows())
        {
            var build = Environment.OSVersion.Version.Build;
            return build >= 22000 ? $"Windows 11 (Build {build})" : $"Windows 10 (Build {build})";
        }

        return Environment.OSVersion.VersionString;
    }

    private sealed class DesktopFallbackDirectoryResolver : IActiveTargetDirectoryResolver
    {
        public string ResolveTargetDirectory(MonitorInfo? activeMonitor, float? dropNormalizedX, float? dropNormalizedY) =>
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        public void NotifyFilePlaced(string directoryPath, string fullFilePath) { }
    }

    private sealed class NoOpClipboardProvider : IClipboardProvider
    {
        public uint GetSequenceNumber() => 0;
        public Task<string?> GetTextAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task SetTextAsync(string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
