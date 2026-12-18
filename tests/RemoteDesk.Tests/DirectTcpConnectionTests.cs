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
using RemoteDesk.Network.Transport;
using RemoteDesk.Viewer;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class DirectTcpConnectionTests : IDisposable
{
    private readonly List<string> _tempFiles = new();
    private readonly List<string> _tempDirs = new();

    [Fact]
    public async Task FrameStream_RoundTripMultipleFrames_PreservesOrderAndLargePayload()
    {
        using var memory = new MemoryStream();
        var writer = new FrameStream(memory);

        var largePayload = new byte[128 * 1024];
        new Random(42).NextBytes(largePayload);

        await writer.WriteFrameAsync(FrameType.Hello, "{\"hello\":true}"u8.ToArray());
        await writer.WriteFrameAsync(FrameType.Ping, TransportPayloadSerializer.SerializeTimestamp(123456789));
        await writer.WriteFrameAsync(FrameType.VideoFrame, largePayload);

        memory.Position = 0;
        var reader = new FrameStream(memory);

        var f1 = await reader.ReadFrameAsync();
        var f2 = await reader.ReadFrameAsync();
        var f3 = await reader.ReadFrameAsync();
        var eof = await reader.ReadFrameAsync();

        Assert.NotNull(f1);
        Assert.Equal(FrameType.Hello, f1!.Type);

        Assert.NotNull(f2);
        Assert.Equal(FrameType.Ping, f2!.Type);
        Assert.True(TransportPayloadSerializer.TryReadTimestamp(f2.Payload, out var ts));
        Assert.Equal(123456789, ts);

        Assert.NotNull(f3);
        Assert.Equal(FrameType.VideoFrame, f3!.Type);
        Assert.Equal(largePayload, f3.Payload);

        Assert.Null(eof);
    }

    [Fact]
    public async Task FrameStream_RejectsOversizedFrameLength()
    {
        using var memory = new MemoryStream();
        var writer = new FrameStream(memory, maxPayloadBytes: 1024);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.WriteFrameAsync(FrameType.VideoFrame, new byte[2048]));
    }

    [Fact]
    public async Task Viewer_ConnectsDirectlyToHost_BidirectionalHeartbeat_AndHostTerminatesSession()
    {
        var (hostDevices, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();

        var hostOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-HOST-OFFICE",
            TcpControlPort = 0, // Ephemeral TCP port
            SessionHeartbeatTimeout = TimeSpan.FromSeconds(5)
        };

        var viewerOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-VIEWER-IT",
            TcpControlPort = 0,
            AllowLoopbackConnections = true,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SessionHeartbeatInterval = TimeSpan.FromMilliseconds(250),
            SessionHeartbeatTimeout = TimeSpan.FromSeconds(5)
        };

        var stubNet = new TestNetworkStub();

        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        await using var host = new HostBackgroundService(
            hostOptions,
            stubNet,
            hostHistory,
            new EmptyCaptureFactory(),
            new NoOpInputInjector(),
            certProvider,
            TestSecurityFixtures.AlwaysApprove(),
            TestSecurityFixtures.AlwaysApproveFileTransfer(),
            NullLogger<HostBackgroundService>.Instance,
            IPAddress.Loopback);

        await using var viewer = new ViewerSessionManager(
            viewerOptions,
            stubNet,
            viewerDevices,
            viewerHistory,
            NullLogger<ViewerSessionManager>.Instance);

        await host.StartHostAsync();
        Assert.Equal(HostServiceState.Ready, host.State);
        Assert.True(host.ListeningPort > 0);

        var rttObserved = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.ActiveSessionsChanged += (_, _) =>
        {
            var s = viewer.ActiveSessions.FirstOrDefault();
            if (s?.LatencyMs is int ms)
            {
                rttObserved.TrySetResult(ms);
            }
        };

        // Direct TCP connect by IP:Port
        var result = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.Session);
        Assert.Equal("PC-HOST-OFFICE", result.Session!.RemoteDeviceName);
        Assert.Equal(1, viewer.ActiveSessionCount);
        Assert.Equal(1, host.ActiveIncomingSessions);

        // Verify live heartbeat Ping/Pong populates RTT latency
        var latencyMs = await rttObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(latencyMs, 0, 2000);

        // Host terminates the session -> Viewer must receive Disconnect automatically
        var viewerDisconnected = new TaskCompletionSource<SessionDisconnectedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.SessionDisconnected += (_, args) => viewerDisconnected.TrySetResult(args);

        var hostSessionId = host.IncomingSessions[0].SessionId;
        await host.DisconnectIncomingSessionAsync(hostSessionId);

        var disconnectArgs = await viewerDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Host", disconnectArgs.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, viewer.ActiveSessionCount);
        Assert.Equal(0, host.ActiveIncomingSessions);

        // Verify both sides persisted SQLite connection history
        var viewerLogs = await viewerHistory.GetRecentAsync(10);
        var hostLogs = await hostHistory.GetRecentAsync(10);

        Assert.Single(viewerLogs);
        Assert.Equal(SessionDirection.OutgoingViewer, viewerLogs[0].Direction);
        Assert.Equal(SessionEndStatus.Completed, viewerLogs[0].Status);

        Assert.Single(hostLogs);
        Assert.Equal(SessionDirection.IncomingHost, hostLogs[0].Direction);
        Assert.Equal(SessionEndStatus.Completed, hostLogs[0].Status);
    }

    [Fact]
    public async Task Viewer_ConnectToPausedHost_IsRejectedGracefully()
    {
        var (_, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();

        var hostOptions = new RemoteDeskOptions { DeviceName = "PC-PAUSED", TcpControlPort = 0 };
        var viewerOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-VIEWER",
            AllowLoopbackConnections = true,
            ConnectTimeout = TimeSpan.FromSeconds(3)
        };
        var stubNet = new TestNetworkStub();

        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);
        await using var host = new HostBackgroundService(hostOptions, stubNet, hostHistory, new EmptyCaptureFactory(), new NoOpInputInjector(), certProvider, TestSecurityFixtures.AlwaysApprove(), TestSecurityFixtures.AlwaysApproveFileTransfer(), NullLogger<HostBackgroundService>.Instance, IPAddress.Loopback);
        await using var viewer = new ViewerSessionManager(viewerOptions, stubNet, viewerDevices, viewerHistory, NullLogger<ViewerSessionManager>.Instance);

        await host.StartHostAsync();
        await host.PauseHostAsync();

        var result = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");

        Assert.False(result.Succeeded);
        Assert.Contains("dijeda", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, viewer.ActiveSessionCount);

        var history = await viewerHistory.GetRecentAsync(10);
        Assert.Single(history);
        Assert.Equal(SessionEndStatus.Rejected, history[0].Status);
    }

    [Fact]
    public async Task Viewer_ConnectToClosedPort_HandlesConnectionRefusedCleanly()
    {
        var (viewerDevices, viewerHistory) = CreateTempRepositories();
        var closedPort = GetClosedTcpPort();

        var viewerOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-VIEWER",
            AllowLoopbackConnections = true,
            ConnectTimeout = TimeSpan.FromSeconds(3)
        };

        await using var viewer = new ViewerSessionManager(
            viewerOptions,
            new TestNetworkStub(),
            viewerDevices,
            viewerHistory,
            NullLogger<ViewerSessionManager>.Instance);

        var result = await viewer.ConnectAsync($"127.0.0.1:{closedPort}");

        Assert.False(result.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
        Assert.Equal(0, viewer.ActiveSessionCount);

        var history = await viewerHistory.GetRecentAsync(10);
        Assert.Single(history);
        Assert.Equal(SessionEndStatus.Failed, history[0].Status);
    }

    private (SqliteDeviceRepository Devices, SqliteConnectionHistoryRepository History) CreateTempRepositories()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"remotedesk_tcp_{Guid.NewGuid():N}.db");
        _tempFiles.Add(dbPath);

        var factory = new SqliteConnectionFactory(dbPath);
        var init = new SqliteDatabaseInitializer(factory, NullLogger<SqliteDatabaseInitializer>.Instance);
        return (
            new SqliteDeviceRepository(factory, init),
            new SqliteConnectionHistoryRepository(factory, init));
    }

    private static int GetClosedTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public void Dispose()
    {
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
                // Best effort
            }
        }

        TestSecurityFixtures.CleanupDirectories(_tempDirs);
    }

    private sealed class TestNetworkStub : INetworkInterfaceService
    {
        public IReadOnlyList<LanAdapterInfo> GetActiveLanAdapters() =>
        [
            new LanAdapterInfo("Ethernet", "Test LAN", "192.168.1.10", "255.255.255.0", "192.168.1.255", false)
        ];

        public string GetPrimaryLocalIpAddress() => "192.168.1.10";

        public LocalEndpointInfo GetLocalEndpointInfo(string deviceId, int controlPort, int discoveryPort, HostServiceState hostState) =>
            new()
            {
                DeviceId = deviceId,
                MachineName = deviceId,
                PrimaryIpAddress = "192.168.1.10",
                AllLocalIpAddresses = ["192.168.1.10"],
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
