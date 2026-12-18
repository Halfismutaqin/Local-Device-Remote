using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Network.Discovery;

public sealed class UdpDeviceDiscoveryService : IDeviceDiscoveryService, IHostedService, IAsyncDisposable
{
    private const string LocalNodeIdSettingKey = "LocalNodeId";

    private readonly RemoteDeskOptions _options;
    private readonly IDeviceRepository _deviceRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly INetworkInterfaceService _networkService;
    private readonly IHostService _hostService;
    private readonly ILogger<UdpDeviceDiscoveryService> _logger;
    private readonly IReadOnlyList<IPEndPoint>? _overrideTargets;
    private readonly IPAddress _bindAddress;

    private readonly ConcurrentDictionary<string, TrackedPeer> _onlinePeers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _stateLock = new();

    private UdpClient? _udpClient;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _announceTask;
    private Task? _sweepTask;
    private bool _isRunning;
    private string _statusMessage = "UDP Discovery belum dijalankan.";
    private string _localNodeId = Guid.NewGuid().ToString("N");

    public UdpDeviceDiscoveryService(
        RemoteDeskOptions options,
        IDeviceRepository deviceRepository,
        ISettingsRepository settingsRepository,
        INetworkInterfaceService networkService,
        IHostService hostService,
        ILogger<UdpDeviceDiscoveryService> logger,
        IPAddress? bindAddress = null,
        IReadOnlyList<IPEndPoint>? overrideBroadcastTargets = null)
    {
        _options = options;
        _deviceRepository = deviceRepository;
        _settingsRepository = settingsRepository;
        _networkService = networkService;
        _hostService = hostService;
        _logger = logger;
        _bindAddress = bindAddress ?? IPAddress.Any;
        _overrideTargets = overrideBroadcastTargets;
    }

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _isRunning;
            }
        }
    }

    public string LocalNodeId => _localNodeId;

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

    public event EventHandler<DeviceInfo>? DeviceUpdated;
    public event EventHandler? DevicesChanged;
    public event EventHandler<DiscoveryStateChangedEventArgs>? StateChanged;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _localNodeId = await LoadOrCreateNodeIdAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await _deviceRepository.MarkAllOfflineAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to reset cached device statuses on startup.");
        }

        try
        {
            var client = new UdpClient(AddressFamily.InterNetwork);
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            client.EnableBroadcast = true;
            client.Client.Bind(new IPEndPoint(_bindAddress, _options.UdpDiscoveryPort));

            // Suppress Windows UDP ICMP Port Unreachable (SIO_UDP_CONNRESET) exceptions on broadcast/unicast probes
            if (OperatingSystem.IsWindows())
            {
                const int sioUdpConnReset = -1744830452;
                try
                {
                    client.Client.IOControl((IOControlCode)sioUdpConnReset, [0, 0, 0, 0], null);
                }
                catch (SocketException)
                {
                    // Optional tuning; safe to continue if unavailable.
                }
            }

            _udpClient = client;
            ListeningPort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;
            _cts = new CancellationTokenSource();

            _hostService.StateChanged += OnHostStateChanged;

            _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token), _cts.Token);
            _announceTask = Task.Run(() => AnnounceLoopAsync(_cts.Token), _cts.Token);
            _sweepTask = Task.Run(() => ExpirationSweepLoopAsync(_cts.Token), _cts.Token);

            UpdateState(true, $"UDP Discovery aktif di port {ListeningPort}");
            _logger.LogInformation(
                "UDP Device Discovery started on {BindAddress}:{Port} (NodeId={NodeId})",
                _bindAddress,
                ListeningPort,
                _localNodeId);

            // Immediate initial scan & announce so peers appear right away
            await TriggerScanAsync(cancellationToken).ConfigureAwait(false);
            await BroadcastAnnounceAsync(_hostService.State == HostServiceState.Ready, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            UpdateState(false, $"Gagal memulai UDP Discovery di port {_options.UdpDiscoveryPort}: {ex.Message}");
            _logger.LogError(ex, "Failed to bind UDP Discovery socket on port {Port}", _options.UdpDiscoveryPort);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _hostService.StateChanged -= OnHostStateChanged;

        if (IsRunning)
        {
            try
            {
                await BroadcastGoodbyeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error broadcasting goodbye during shutdown.");
            }
        }

        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        _udpClient?.Close();
        _udpClient?.Dispose();
        _udpClient = null;

        var tasks = new[] { _receiveTask, _announceTask, _sweepTask }.Where(t => t is not null).Cast<Task>().ToArray();
        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Expected during cancellation
            }
        }

        _cts?.Dispose();
        _cts = null;

        UpdateState(false, "UDP Discovery dihentikan.");
        _logger.LogInformation("UDP Device Discovery stopped.");
    }

    public async Task TriggerScanAsync(CancellationToken cancellationToken = default)
    {
        if (!IsRunning || _udpClient is null)
        {
            return;
        }

        var probe = CreatePacket(DiscoveryPacketType.DiscoverProbe, acceptingConnections: _hostService.State == HostServiceState.Ready);
        await SendToDiscoveryTargetsAsync(probe, includeManualDevices: true, cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("Sent UDP LAN discovery probe from NodeId={NodeId}", _localNodeId);
    }

    public async Task BroadcastAnnounceAsync(bool acceptingConnections, CancellationToken cancellationToken = default)
    {
        if (!IsRunning || _udpClient is null)
        {
            return;
        }

        var packet = CreatePacket(DiscoveryPacketType.Announce, acceptingConnections);
        await SendToDiscoveryTargetsAsync(packet, includeManualDevices: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task BroadcastGoodbyeAsync(CancellationToken cancellationToken = default)
    {
        if (_udpClient is null)
        {
            return;
        }

        var packet = CreatePacket(DiscoveryPacketType.Goodbye, acceptingConnections: false);
        await SendToDiscoveryTargetsAsync(packet, includeManualDevices: false, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var client = _udpClient;
            if (client is null)
            {
                break;
            }

            try
            {
                var result = await client.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (!DiscoveryPacketSerializer.TryDeserialize(result.Buffer, out var packet) || packet is null)
                {
                    continue;
                }

                // Ignore our own broadcast packets
                if (string.Equals(packet.NodeId, _localNodeId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                await HandleIncomingPacketAsync(packet, result.RemoteEndPoint, cancellationToken).ConfigureAwait(false);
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
                _logger.LogDebug(ex, "UDP receive socket closed during shutdown.");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Transient error while receiving UDP discovery datagram.");
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleIncomingPacketAsync(
        DiscoveryPacket packet,
        IPEndPoint remoteEndPoint,
        CancellationToken cancellationToken)
    {
        var remoteIp = remoteEndPoint.Address.MapToIPv4().ToString();
        var nowUtc = DateTimeOffset.UtcNow;

        switch (packet.Type)
        {
            case DiscoveryPacketType.DiscoverProbe:
                await UpsertDiscoveredPeerAsync(packet, remoteIp, latencyMs: null, nowUtc, cancellationToken).ConfigureAwait(false);
                await SendReplyAsync(remoteEndPoint, packet.SentAtUnixMs, cancellationToken).ConfigureAwait(false);
                break;

            case DiscoveryPacketType.Announce:
                await UpsertDiscoveredPeerAsync(packet, remoteIp, latencyMs: null, nowUtc, cancellationToken).ConfigureAwait(false);
                break;

            case DiscoveryPacketType.AnnounceReply:
                int? latencyMs = null;
                if (packet.EchoSentAtUnixMs.HasValue)
                {
                    var elapsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - packet.EchoSentAtUnixMs.Value;
                    if (elapsed is >= 0 and <= 10_000)
                    {
                        latencyMs = (int)elapsed;
                    }
                }

                await UpsertDiscoveredPeerAsync(packet, remoteIp, latencyMs, nowUtc, cancellationToken).ConfigureAwait(false);
                break;

            case DiscoveryPacketType.Goodbye:
                await MarkPeerOfflineAsync(remoteIp, nowUtc, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task UpsertDiscoveredPeerAsync(
        DiscoveryPacket packet,
        string remoteIp,
        int? latencyMs,
        DateTimeOffset seenUtc,
        CancellationToken cancellationToken)
    {
        var status = packet.AcceptingConnections ? DeviceStatus.Online : DeviceStatus.Offline;
        var existingTracked = _onlinePeers.TryGetValue(remoteIp, out var previous);
        var effectiveLatency = latencyMs ?? previous?.LatencyMs;

        var device = new DeviceInfo
        {
            Id = packet.NodeId,
            DeviceName = packet.DeviceName.Trim(),
            IpAddress = remoteIp,
            Port = packet.ControlPort,
            OsVersion = string.IsNullOrWhiteSpace(packet.OsVersion) ? "Windows" : packet.OsVersion.Trim(),
            Status = status,
            LastSeenUtc = seenUtc,
            LatencyMs = status == DeviceStatus.Online ? effectiveLatency : null
        };

        if (status == DeviceStatus.Online)
        {
            _onlinePeers[remoteIp] = new TrackedPeer(packet.NodeId, remoteIp, seenUtc, effectiveLatency);
        }
        else
        {
            _onlinePeers.TryRemove(remoteIp, out _);
        }

        await _deviceRepository.UpsertAsync(device, cancellationToken).ConfigureAwait(false);

        if (!existingTracked || previous?.LatencyMs != effectiveLatency || status == DeviceStatus.Offline)
        {
            _logger.LogInformation(
                "LAN peer {Status}: {DeviceName} ({Ip}:{Port}, Latency={Latency}ms)",
                status,
                device.DeviceName,
                device.IpAddress,
                device.Port,
                device.LatencyMs?.ToString() ?? "-");
        }

        DeviceUpdated?.Invoke(this, device);
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task MarkPeerOfflineAsync(string remoteIp, DateTimeOffset seenUtc, CancellationToken cancellationToken)
    {
        _onlinePeers.TryRemove(remoteIp, out _);
        await _deviceRepository.SetStatusByIpAsync(remoteIp, DeviceStatus.Offline, latencyMs: null, seenUtc, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("LAN peer went offline (Goodbye): {Ip}", remoteIp);
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task SendReplyAsync(IPEndPoint targetEndPoint, long echoSentAtUnixMs, CancellationToken cancellationToken)
    {
        var client = _udpClient;
        if (client is null)
        {
            return;
        }

        var reply = CreatePacket(
            DiscoveryPacketType.AnnounceReply,
            acceptingConnections: _hostService.State == HostServiceState.Ready,
            echoSentAtUnixMs: echoSentAtUnixMs);

        var bytes = DiscoveryPacketSerializer.Serialize(reply);
        try
        {
            await client.SendAsync(bytes, targetEndPoint, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to send discovery reply to {Endpoint}", targetEndPoint);
        }
    }

    private async Task AnnounceLoopAsync(CancellationToken cancellationToken)
    {
        var interval = _options.DiscoveryAnnounceInterval > TimeSpan.FromMilliseconds(200)
            ? _options.DiscoveryAnnounceInterval
            : TimeSpan.FromSeconds(4);

        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                if (_hostService.State == HostServiceState.Ready)
                {
                    await BroadcastAnnounceAsync(acceptingConnections: true, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Transient error during periodic UDP announce.");
            }
        }
    }

    private async Task ExpirationSweepLoopAsync(CancellationToken cancellationToken)
    {
        var sweepInterval = _options.DiscoverySweepInterval > TimeSpan.FromMilliseconds(100)
            ? _options.DiscoverySweepInterval
            : TimeSpan.FromSeconds(3);

        using var timer = new PeriodicTimer(sweepInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                var changed = false;

                foreach (var kvp in _onlinePeers)
                {
                    if (now - kvp.Value.LastSeenUtc > _options.DiscoveryPeerTimeout)
                    {
                        if (_onlinePeers.TryRemove(kvp.Key, out var expired))
                        {
                            await _deviceRepository.SetStatusByIpAsync(
                                expired.IpAddress,
                                DeviceStatus.Offline,
                                latencyMs: null,
                                cancellationToken: cancellationToken).ConfigureAwait(false);

                            _logger.LogInformation("LAN peer timed out and marked Offline: {Ip}", expired.IpAddress);
                            changed = true;
                        }
                    }
                }

                if (changed)
                {
                    DevicesChanged?.Invoke(this, EventArgs.Empty);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Transient error during peer timeout sweep.");
            }
        }
    }

    private async Task SendToDiscoveryTargetsAsync(
        DiscoveryPacket packet,
        bool includeManualDevices,
        CancellationToken cancellationToken)
    {
        var client = _udpClient;
        if (client is null)
        {
            return;
        }

        var payload = DiscoveryPacketSerializer.Serialize(packet);
        var targets = new HashSet<IPEndPoint>();

        if (_overrideTargets is not null)
        {
            foreach (var endpoint in _overrideTargets)
            {
                targets.Add(endpoint);
            }
        }
        else
        {
            foreach (var adapter in _networkService.GetActiveLanAdapters())
            {
                if (IPAddress.TryParse(adapter.BroadcastAddress, out var broadcastIp))
                {
                    targets.Add(new IPEndPoint(broadcastIp, _options.UdpDiscoveryPort));
                }
            }

            targets.Add(new IPEndPoint(IPAddress.Broadcast, _options.UdpDiscoveryPort));

            // Also send unicast discovery probe to saved manual devices (supports routed enterprise VLANs)
            if (includeManualDevices)
            {
                try
                {
                    var savedDevices = await _deviceRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
                    foreach (var saved in savedDevices)
                    {
                        if (saved.IsManuallyAdded && IPAddress.TryParse(saved.IpAddress, out var savedIp))
                        {
                            targets.Add(new IPEndPoint(savedIp, _options.UdpDiscoveryPort));
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not query manual devices for unicast discovery probe.");
                }
            }
        }

        foreach (var endpoint in targets)
        {
            try
            {
                await client.SendAsync(payload, endpoint, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to send UDP discovery packet to {Endpoint}", endpoint);
            }
        }
    }

    private DiscoveryPacket CreatePacket(
        DiscoveryPacketType type,
        bool acceptingConnections,
        long? echoSentAtUnixMs = null)
    {
        return new DiscoveryPacket
        {
            Type = type,
            NodeId = _localNodeId,
            DeviceName = string.IsNullOrWhiteSpace(_options.DeviceName) ? Environment.MachineName : _options.DeviceName.Trim(),
            ControlPort = _options.TcpControlPort,
            OsVersion = GetFriendlyOsVersion(),
            AcceptingConnections = acceptingConnections,
            SentAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            EchoSentAtUnixMs = echoSentAtUnixMs
        };
    }

    private async Task<string> LoadOrCreateNodeIdAsync(CancellationToken cancellationToken)
    {
        try
        {
            var existing = await _settingsRepository.GetAsync(LocalNodeIdSettingKey, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(existing))
            {
                return existing;
            }

            var generated = Guid.NewGuid().ToString("N");
            await _settingsRepository.SetAsync(LocalNodeIdSettingKey, generated, cancellationToken).ConfigureAwait(false);
            return generated;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load persistent LocalNodeId; using ephemeral ID.");
            return Guid.NewGuid().ToString("N");
        }
    }

    private void OnHostStateChanged(object? sender, HostServiceState state)
    {
        if (!IsRunning)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (state == HostServiceState.Ready)
                {
                    await BroadcastAnnounceAsync(acceptingConnections: true).ConfigureAwait(false);
                }
                else if (state is HostServiceState.Paused or HostServiceState.Stopped)
                {
                    await BroadcastGoodbyeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error broadcasting host state transition ({State}).", state);
            }
        });
    }

    private void UpdateState(bool running, string message)
    {
        lock (_stateLock)
        {
            _isRunning = running;
            _statusMessage = message;
        }

        StateChanged?.Invoke(this, new DiscoveryStateChangedEventArgs(running, ListeningPort, message));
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

    private sealed record TrackedPeer(string NodeId, string IpAddress, DateTimeOffset LastSeenUtc, int? LatencyMs);
}
