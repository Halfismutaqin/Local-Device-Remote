using System.IO;
using System.Net;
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
using RemoteDesk.Viewer;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class ClipboardAndMultiMonitorTests : IDisposable
{
    private readonly List<string> _tempFiles = new();
    private readonly List<string> _tempDirs = new();

    [Fact]
    public async Task ClipboardSync_BlockedWhenHostDisablesPermission()
    {
        var (_, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();
        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        var hostClipboard = new InMemoryClipboardProvider("HOST-INITIAL");
        var hostOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-CLIP-DENY",
            TcpControlPort = 0,
            RequireHostApproval = false,
            EnableClipboardSync = false // Disabled by default
        };
        var viewerOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-VIEWER",
            AllowLoopbackConnections = true,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        var stubNet = new TestNetworkStub();

        await using var host = new HostBackgroundService(
            hostOptions, stubNet, hostHistory, new EmptyCaptureFactory(), new NoOpInputInjector(),
            certProvider, TestSecurityFixtures.AlwaysApprove(), TestSecurityFixtures.AlwaysApproveFileTransfer(),
            NullLogger<HostBackgroundService>.Instance, IPAddress.Loopback, clipboardProvider: hostClipboard);

        await using var viewer = new ViewerSessionManager(
            viewerOptions, stubNet, viewerDevices, viewerHistory, NullLogger<ViewerSessionManager>.Instance);

        await host.StartHostAsync();

        var permReceived = new TaskCompletionSource<SessionClipboardEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.ClipboardUpdated += (_, args) => permReceived.TrySetResult(args);

        var conn = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
        Assert.True(conn.Succeeded, conn.Message);

        var perm = await permReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(perm.HostAllowsClipboardSync);

        // Even if Viewer tries to opt in and push text, Host must NOT touch its clipboard
        await viewer.SetClipboardSyncEnabledAsync(conn.Session!.SessionId, true);
        await viewer.SendClipboardTextAsync(conn.Session.SessionId, "UNAUTHORIZED-TEXT");
        await Task.Delay(250);

        Assert.Equal("HOST-INITIAL", hostClipboard.CurrentText);

        await viewer.DisconnectAsync(conn.Session.SessionId);
    }

    [Fact]
    public async Task ClipboardSync_BidirectionalWhenBothPermitted_SyncsViewerToHostAndHostToViewer()
    {
        var (_, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();
        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        var hostClipboard = new InMemoryClipboardProvider("HOST-START");
        var hostOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-CLIP-ALLOW",
            TcpControlPort = 0,
            RequireHostApproval = false,
            EnableClipboardSync = true
        };
        var viewerOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-VIEWER",
            AllowLoopbackConnections = true,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        var stubNet = new TestNetworkStub();

        await using var host = new HostBackgroundService(
            hostOptions, stubNet, hostHistory, new EmptyCaptureFactory(), new NoOpInputInjector(),
            certProvider, TestSecurityFixtures.AlwaysApprove(), TestSecurityFixtures.AlwaysApproveFileTransfer(),
            NullLogger<HostBackgroundService>.Instance, IPAddress.Loopback, clipboardProvider: hostClipboard);

        await using var viewer = new ViewerSessionManager(
            viewerOptions, stubNet, viewerDevices, viewerHistory, NullLogger<ViewerSessionManager>.Instance);

        await host.StartHostAsync();

        var hostAllowedTcs = new TaskCompletionSource<SessionClipboardEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostReplyTextTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        viewer.ClipboardUpdated += (_, args) =>
        {
            if (args.HostAllowsClipboardSync && !args.IsTextUpdate)
            {
                hostAllowedTcs.TrySetResult(args);
            }
            else if (args.IsTextUpdate && !string.IsNullOrEmpty(args.Text))
            {
                hostReplyTextTcs.TrySetResult(args.Text);
            }
        };

        var conn = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
        Assert.True(conn.Succeeded, conn.Message);
        var sessionId = conn.Session!.SessionId;

        var status = await hostAllowedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(status.HostAllowsClipboardSync);

        // Viewer explicitly opts in and sends text -> Host receives it
        await viewer.SetClipboardSyncEnabledAsync(sessionId, true);
        await viewer.SendClipboardTextAsync(sessionId, "Halo dari Viewer LDR!");

        await hostClipboard.WaitForTextAsync("Halo dari Viewer LDR!", TimeSpan.FromSeconds(5));
        Assert.Equal("Halo dari Viewer LDR!", hostClipboard.CurrentText);

        // Host user copies new text -> Host watcher pushes it back to Viewer automatically
        hostClipboard.SimulateUserCopy("Balasan teks dari Host LDR!");
        var receivedOnViewer = await hostReplyTextTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Balasan teks dari Host LDR!", receivedOnViewer);

        await viewer.DisconnectAsync(sessionId);
    }

    [Fact]
    public async Task MultiMonitor_HotPlugRefresh_UpdatesListAndFallsBackToPrimaryWhenUnplugged()
    {
        var (_, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();
        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        var hotPlugFactory = new HotPlugCaptureFactory();
        var hostOptions = new RemoteDeskOptions { DeviceName = "PC-MULTIMON", TcpControlPort = 0, RequireHostApproval = false };
        var viewerOptions = new RemoteDeskOptions { DeviceName = "PC-VIEWER", AllowLoopbackConnections = true, ConnectTimeout = TimeSpan.FromSeconds(5) };
        var stubNet = new TestNetworkStub();

        await using var host = new HostBackgroundService(
            hostOptions, stubNet, hostHistory, hotPlugFactory, new NoOpInputInjector(),
            certProvider, TestSecurityFixtures.AlwaysApprove(), TestSecurityFixtures.AlwaysApproveFileTransfer(),
            NullLogger<HostBackgroundService>.Instance, IPAddress.Loopback);

        await using var viewer = new ViewerSessionManager(
            viewerOptions, stubNet, viewerDevices, viewerHistory, NullLogger<ViewerSessionManager>.Instance);

        await host.StartHostAsync();

        var initialTwoMonitors = new TaskCompletionSource<SessionMonitorsEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var switchedToSecond = new TaskCompletionSource<SessionMonitorsEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterUnplugPrimary = new TaskCompletionSource<SessionMonitorsEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        viewer.MonitorListReceived += (_, args) =>
        {
            if (args.Monitors.Count == 2 && args.ActiveMonitorIndex == 0)
                initialTwoMonitors.TrySetResult(args);
            else if (args.Monitors.Count == 2 && args.ActiveMonitorIndex == 1)
                switchedToSecond.TrySetResult(args);
            else if (args.Monitors.Count == 1 && args.ActiveMonitorIndex == 0)
                afterUnplugPrimary.TrySetResult(args);
        };

        var conn = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
        Assert.True(conn.Succeeded, conn.Message);
        var sessionId = conn.Session!.SessionId;

        await initialTwoMonitors.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Switch to Monitor 2
        await viewer.UpdateStreamConfigAsync(sessionId, VideoQualityPreset.Balanced, monitorIndex: 1, requestKeyFrame: true);
        await switchedToSecond.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Simulate Monitor 2 unplugged -> request monitor refresh -> Host safely falls back to Monitor 0
        hotPlugFactory.UnplugSecondaryMonitor();
        await viewer.UpdateStreamConfigAsync(sessionId, VideoQualityPreset.Balanced, monitorIndex: 1, requestKeyFrame: false, requestMonitorRefresh: true);

        var updated = await afterUnplugPrimary.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(updated.Monitors);
        Assert.Equal(0, updated.ActiveMonitorIndex);

        await viewer.DisconnectAsync(sessionId);
    }

    private (SqliteDeviceRepository Devices, SqliteConnectionHistoryRepository History) CreateTempRepositories()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"remotedesk_clip_{Guid.NewGuid():N}.db");
        _tempFiles.Add(dbPath);

        var factory = new SqliteConnectionFactory(dbPath);
        var init = new SqliteDatabaseInitializer(factory, NullLogger<SqliteDatabaseInitializer>.Instance);
        return (
            new SqliteDeviceRepository(factory, init),
            new SqliteConnectionHistoryRepository(factory, init));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in _tempFiles)
        {
            try { if (File.Exists(file)) File.Delete(file); } catch { }
        }

        TestSecurityFixtures.CleanupDirectories(_tempDirs);
    }

    private sealed class InMemoryClipboardProvider : IClipboardProvider
    {
        private readonly object _lock = new();
        private string? _text;
        private uint _sequence = 1;

        public InMemoryClipboardProvider(string initialText) => _text = initialText;

        public string? CurrentText { get { lock (_lock) return _text; } }

        public uint GetSequenceNumber() { lock (_lock) return _sequence; }

        public Task<string?> GetTextAsync(CancellationToken cancellationToken = default)
        {
            lock (_lock) return Task.FromResult(_text);
        }

        public Task SetTextAsync(string text, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                _text = text;
                _sequence++;
            }
            return Task.CompletedTask;
        }

        public void SimulateUserCopy(string newText)
        {
            lock (_lock)
            {
                _text = newText;
                _sequence++;
            }
        }

        public async Task WaitForTextAsync(string expected, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (string.Equals(CurrentText, expected, StringComparison.Ordinal))
                    return;
                await Task.Delay(25);
            }

            throw new TimeoutException($"Clipboard did not receive '{expected}'. Current: '{CurrentText}'");
        }
    }

    private sealed class HotPlugCaptureFactory : IScreenCaptureFactory
    {
        private List<MonitorDescriptor> _monitors =
        [
            new(new IntPtr(1), new MonitorInfo(0, "DISPLAY1", "Monitor 1 (1920x1080)", 0, 0, 1920, 1080, true)),
            new(new IntPtr(2), new MonitorInfo(1, "DISPLAY2", "Monitor 2 (1280x720)", 1920, 0, 1280, 720, false))
        ];

        public void UnplugSecondaryMonitor()
        {
            _monitors = [_monitors[0]];
        }

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => _monitors;

        public IScreenCaptureSession CreateCaptureSession(int monitorIndex, int targetFps)
        {
            var selected = monitorIndex >= 0 && monitorIndex < _monitors.Count ? _monitors[monitorIndex] : _monitors[0];
            return new SilentCaptureSession(selected, targetFps);
        }
    }

    private sealed class SilentCaptureSession(MonitorDescriptor monitor, int fps) : IScreenCaptureSession
    {
        public string BackendName => "Test Capture";
        public MonitorInfo Monitor => monitor.Info;
        public int TargetFps { get; set; } = fps;
        public event EventHandler<CapturedFrame>? FrameArrived { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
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
}
