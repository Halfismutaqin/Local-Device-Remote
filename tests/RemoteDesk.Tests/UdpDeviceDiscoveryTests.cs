using System.IO;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Models;
using RemoteDesk.Data;
using RemoteDesk.Data.Repositories;
using RemoteDesk.Host;
using RemoteDesk.Host.Capture;
using RemoteDesk.Host.Input;
using RemoteDesk.Network.Discovery;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class UdpDeviceDiscoveryTests : IDisposable
{
    private readonly List<string> _tempFiles = new();
    private readonly List<string> _tempDirs = new();
    private readonly List<IDisposable> _disposables = new();
    private readonly List<HostBackgroundService> _hostsToDispose = new();

    [Fact]
    public void DiscoveryPacketSerializer_RoundTripValidPacket_Succeeds()
    {
        var original = new DiscoveryPacket
        {
            Type = DiscoveryPacketType.AnnounceReply,
            NodeId = "node-abc-123",
            DeviceName = "PC-FINANCE-01",
            ControlPort = 49153,
            OsVersion = "Windows 11",
            AcceptingConnections = true,
            SentAtUnixMs = 1700000000000,
            EchoSentAtUnixMs = 1699999999990
        };

        var bytes = DiscoveryPacketSerializer.Serialize(original);
        var ok = DiscoveryPacketSerializer.TryDeserialize(bytes, out var parsed);

        Assert.True(ok);
        Assert.NotNull(parsed);
        Assert.Equal(original.NodeId, parsed!.NodeId);
        Assert.Equal(original.DeviceName, parsed.DeviceName);
        Assert.Equal(original.ControlPort, parsed.ControlPort);
        Assert.Equal(original.EchoSentAtUnixMs, parsed.EchoSentAtUnixMs);
    }

    [Fact]
    public void DiscoveryPacketSerializer_RejectsMalformedOrInvalidMagicOrOversized()
    {
        Assert.False(DiscoveryPacketSerializer.TryDeserialize("not-json"u8, out _));
        Assert.False(DiscoveryPacketSerializer.TryDeserialize(new byte[DiscoveryPacket.MaxPacketBytes + 1], out _));

        var badMagic = new DiscoveryPacket
        {
            Magic = "OTHER-APP",
            Type = DiscoveryPacketType.Announce,
            NodeId = "n1",
            DeviceName = "PC"
        };
        Assert.False(DiscoveryPacketSerializer.TryDeserialize(DiscoveryPacketSerializer.Serialize(badMagic), out _));

        var badPort = new DiscoveryPacket
        {
            Type = DiscoveryPacketType.Announce,
            NodeId = "n1",
            DeviceName = "PC",
            ControlPort = 99999
        };
        Assert.False(DiscoveryPacketSerializer.TryDeserialize(DiscoveryPacketSerializer.Serialize(badPort), out _));
    }

    [Fact]
    public async Task TwoPeerNodes_DiscoverEachOther_PreservesFavorites_AndHandlesGoodbye()
    {
        var portA = GetFreeUdpPort();
        var portB = GetFreeUdpPort();

        var (repoA, settingsA, hostA) = CreateNodeServices("PC-ALPHA", portA, 0);
        var (repoB, settingsB, hostB) = CreateNodeServices("PC-BETA", portB, 0);

        await hostA.StartHostAsync();
        await hostB.StartHostAsync();

        // Pre-seed favorite device on Node A for 127.0.0.1 to ensure discovery preserves IsFavorite
        await repoA.UpsertAsync(new DeviceInfo
        {
            DeviceName = "OldName",
            IpAddress = "127.0.0.1",
            Port = hostB.ListeningPort,
            Status = DeviceStatus.Offline,
            IsFavorite = true,
            IsManuallyAdded = true
        });

        var optionsA = new RemoteDeskOptions
        {
            DeviceName = "PC-ALPHA",
            UdpDiscoveryPort = portA,
            TcpControlPort = hostA.ListeningPort,
            DiscoveryAnnounceInterval = TimeSpan.FromSeconds(10),
            DiscoveryPeerTimeout = TimeSpan.FromSeconds(10),
            DiscoverySweepInterval = TimeSpan.FromSeconds(5)
        };
        var optionsB = new RemoteDeskOptions
        {
            DeviceName = "PC-BETA",
            UdpDiscoveryPort = portB,
            TcpControlPort = hostB.ListeningPort,
            DiscoveryAnnounceInterval = TimeSpan.FromSeconds(10),
            DiscoveryPeerTimeout = TimeSpan.FromSeconds(10),
            DiscoverySweepInterval = TimeSpan.FromSeconds(5)
        };

        var stubNet = new LoopbackNetworkStub();

        await using var nodeA = new UdpDeviceDiscoveryService(
            optionsA,
            repoA,
            settingsA,
            stubNet,
            hostA,
            NullLogger<UdpDeviceDiscoveryService>.Instance,
            bindAddress: IPAddress.Loopback,
            overrideBroadcastTargets: [new IPEndPoint(IPAddress.Loopback, portB)]);

        await using var nodeB = new UdpDeviceDiscoveryService(
            optionsB,
            repoB,
            settingsB,
            stubNet,
            hostB,
            NullLogger<UdpDeviceDiscoveryService>.Instance,
            bindAddress: IPAddress.Loopback,
            overrideBroadcastTargets: [new IPEndPoint(IPAddress.Loopback, portA)]);

        var aDiscoveredB = new TaskCompletionSource<DeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        nodeA.DeviceUpdated += (_, dev) =>
        {
            if (dev.DeviceName == "PC-BETA" && dev.Status == DeviceStatus.Online)
            {
                aDiscoveredB.TrySetResult(dev);
            }
        };

        var bDiscoveredA = new TaskCompletionSource<DeviceInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        nodeB.DeviceUpdated += (_, dev) =>
        {
            if (dev.DeviceName == "PC-ALPHA" && dev.Status == DeviceStatus.Online)
            {
                bDiscoveredA.TrySetResult(dev);
            }
        };

        await nodeA.StartAsync(CancellationToken.None);
        await nodeB.StartAsync(CancellationToken.None);

        // Trigger explicit scan from A -> B to test DiscoverProbe + AnnounceReply + latency
        await nodeA.TriggerScanAsync();

        var foundB = await aDiscoveredB.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var foundA = await bDiscoveredA.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("PC-BETA", foundB.DeviceName);
        Assert.Equal(hostB.ListeningPort, foundB.Port);
        Assert.Equal(DeviceStatus.Online, foundB.Status);

        Assert.Equal("PC-ALPHA", foundA.DeviceName);
        Assert.Equal(hostA.ListeningPort, foundA.Port);

        // Verify SQLite persistence and preservation of favorite + manual flags
        var persistedOnA = await repoA.GetByIpAsync("127.0.0.1");
        Assert.NotNull(persistedOnA);
        Assert.Equal("PC-BETA", persistedOnA!.DeviceName);
        Assert.Equal(DeviceStatus.Online, persistedOnA.Status);
        Assert.True(persistedOnA.IsFavorite);
        Assert.True(persistedOnA.IsManuallyAdded);

        // Stopping Node B sends Goodbye -> Node A must mark it Offline
        var offlineTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        nodeA.DevicesChanged += async (_, _) =>
        {
            var current = await repoA.GetByIpAsync("127.0.0.1");
            if (current?.Status == DeviceStatus.Offline)
            {
                offlineTcs.TrySetResult();
            }
        };

        await nodeB.StopAsync(CancellationToken.None);
        await offlineTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var afterGoodbye = await repoA.GetByIpAsync("127.0.0.1");
        Assert.NotNull(afterGoodbye);
        Assert.Equal(DeviceStatus.Offline, afterGoodbye!.Status);
    }

    [Fact]
    public async Task PeerTimeoutSweep_MarksSilentPeerOffline()
    {
        var portA = GetFreeUdpPort();
        var portB = GetFreeUdpPort();

        var (repoA, settingsA, hostA) = CreateNodeServices("PC-MONITOR", portA, 0);
        var (repoB, settingsB, hostB) = CreateNodeServices("PC-SILENT", portB, 0);

        await hostA.StartHostAsync();
        await hostB.StartHostAsync();

        var optionsA = new RemoteDeskOptions
        {
            DeviceName = "PC-MONITOR",
            UdpDiscoveryPort = portA,
            TcpControlPort = 49153,
            DiscoveryAnnounceInterval = TimeSpan.FromMinutes(1),
            DiscoveryPeerTimeout = TimeSpan.FromMilliseconds(450),
            DiscoverySweepInterval = TimeSpan.FromMilliseconds(150)
        };

        var optionsB = new RemoteDeskOptions
        {
            DeviceName = "PC-SILENT",
            UdpDiscoveryPort = portB,
            TcpControlPort = 49156,
            DiscoveryAnnounceInterval = TimeSpan.FromMinutes(1)
        };

        var stubNet = new LoopbackNetworkStub();

        await using var nodeA = new UdpDeviceDiscoveryService(
            optionsA,
            repoA,
            settingsA,
            stubNet,
            hostA,
            NullLogger<UdpDeviceDiscoveryService>.Instance,
            bindAddress: IPAddress.Loopback,
            overrideBroadcastTargets: [new IPEndPoint(IPAddress.Loopback, portB)]);

        await using var nodeB = new UdpDeviceDiscoveryService(
            optionsB,
            repoB,
            settingsB,
            stubNet,
            hostB,
            NullLogger<UdpDeviceDiscoveryService>.Instance,
            bindAddress: IPAddress.Loopback,
            overrideBroadcastTargets: [new IPEndPoint(IPAddress.Loopback, portA)]);

        var seenOnline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timedOutOffline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        nodeA.DeviceUpdated += (_, dev) =>
        {
            if (dev.DeviceName == "PC-SILENT" && dev.Status == DeviceStatus.Online)
                seenOnline.TrySetResult();
        };

        nodeA.DevicesChanged += async (_, _) =>
        {
            if (!seenOnline.Task.IsCompleted) return;
            var current = await repoA.GetByIpAsync("127.0.0.1");
            if (current?.Status == DeviceStatus.Offline)
                timedOutOffline.TrySetResult();
        };

        await nodeA.StartAsync(CancellationToken.None);
        await nodeB.StartAsync(CancellationToken.None);

        await seenOnline.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Node B stops sending beacons (1-minute announce interval) -> sweep on Node A marks it Offline within ~1s
        await timedOutOffline.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var finalState = await repoA.GetByIpAsync("127.0.0.1");
        Assert.NotNull(finalState);
        Assert.Equal(DeviceStatus.Offline, finalState!.Status);
    }

    private (SqliteDeviceRepository DeviceRepo, SqliteSettingsRepository SettingsRepo, HostBackgroundService Host)
        CreateNodeServices(string name, int udpPort, int tcpPort)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"remotedesk_disc_{Guid.NewGuid():N}.db");
        _tempFiles.Add(dbPath);

        var factory = new SqliteConnectionFactory(dbPath);
        var init = new SqliteDatabaseInitializer(factory, NullLogger<SqliteDatabaseInitializer>.Instance);
        var deviceRepo = new SqliteDeviceRepository(factory, init);
        var settingsRepo = new SqliteSettingsRepository(factory, init);
        var historyRepo = new SqliteConnectionHistoryRepository(factory, init);
        var opts = new RemoteDeskOptions
        {
            DeviceName = name,
            UdpDiscoveryPort = udpPort,
            TcpControlPort = tcpPort
        };
        var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);
        _disposables.Add(certProvider);
        var host = new HostBackgroundService(opts, new LoopbackNetworkStub(), historyRepo, new EmptyCaptureFactory(), new NoOpInputInjector(), certProvider, TestSecurityFixtures.AlwaysApprove(), TestSecurityFixtures.AlwaysApproveFileTransfer(), NullLogger<HostBackgroundService>.Instance, IPAddress.Loopback);
        _hostsToDispose.Add(host);

        return (deviceRepo, settingsRepo, host);
    }

    private static int GetFreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    public void Dispose()
    {
        foreach (var host in _hostsToDispose)
        {
            host.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        foreach (var d in _disposables)
        {
            d.Dispose();
        }

        SqliteConnection.ClearAllPools();
        foreach (var file in _tempFiles)
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch
            {
                // Best effort cleanup
            }
        }

        TestSecurityFixtures.CleanupDirectories(_tempDirs);
    }

    private sealed class LoopbackNetworkStub : INetworkInterfaceService
    {
        public IReadOnlyList<LanAdapterInfo> GetActiveLanAdapters() =>
        [
            new LanAdapterInfo("Loopback", "Test Loopback", "127.0.0.1", "255.0.0.0", "127.0.0.1", false)
        ];

        public string GetPrimaryLocalIpAddress() => "127.0.0.1";

        public LocalEndpointInfo GetLocalEndpointInfo(string deviceId, int controlPort, int discoveryPort, HostServiceState hostState) =>
            new()
            {
                DeviceId = deviceId,
                MachineName = deviceId,
                PrimaryIpAddress = "127.0.0.1",
                AllLocalIpAddresses = ["127.0.0.1"],
                ControlPort = controlPort,
                DiscoveryPort = discoveryPort,
                HostState = hostState
            };
    }

    private sealed class EmptyCaptureFactory : IScreenCaptureFactory
    {
        public IReadOnlyList<MonitorDescriptor> GetMonitors() => Array.Empty<MonitorDescriptor>();
        public IScreenCaptureSession CreateCaptureSession(int monitorIndex, int targetFps) => throw new NotSupportedException();
    }

    private sealed class NoOpInputInjector : IInputInjector
    {
        public void Inject(in RemoteInputEvent inputEvent, MonitorInfo? activeMonitor) { }
        public void ReleaseAllHeldInputs() { }
    }
}
