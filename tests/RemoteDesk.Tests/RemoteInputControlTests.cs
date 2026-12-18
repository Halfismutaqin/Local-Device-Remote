using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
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

public sealed class RemoteInputControlTests : IDisposable
{
    private readonly List<string> _tempFiles = new();
    private readonly List<string> _tempDirs = new();

    [Fact]
    public void InputEventSerializer_RoundTrip_MouseAndKeyboardEvents()
    {
        var events = new[]
        {
            new RemoteInputEvent(RemoteInputEventType.MouseMove, 0.25f, 0.75f),
            new RemoteInputEvent(RemoteInputEventType.MouseDown, 0.5f, 0.5f, RemoteMouseButton.Right),
            new RemoteInputEvent(RemoteInputEventType.MouseWheel, 0.4f, 0.6f, WheelDelta: -120),
            new RemoteInputEvent(RemoteInputEventType.KeyDown, VirtualKey: 0x26, ScanCode: 0x48, IsExtendedKey: true),
            new RemoteInputEvent(RemoteInputEventType.KeyUp, VirtualKey: 0x41, ScanCode: 0x1E, IsExtendedKey: false),
            new RemoteInputEvent(RemoteInputEventType.ReleaseAll)
        };

        foreach (var expected in events)
        {
            var bytes = InputEventSerializer.Serialize(in expected);
            Assert.Equal(InputEventSerializer.PacketSize, bytes.Length);

            var ok = InputEventSerializer.TryDeserialize(bytes, out var actual);
            Assert.True(ok);
            Assert.Equal(expected.EventType, actual.EventType);
            Assert.Equal(expected.MouseButton, actual.MouseButton);
            Assert.Equal(expected.VirtualKey, actual.VirtualKey);
            Assert.Equal(expected.ScanCode, actual.ScanCode);
            Assert.Equal(expected.IsExtendedKey, actual.IsExtendedKey);
            Assert.Equal(expected.WheelDelta, actual.WheelDelta);
            Assert.Equal(expected.NormalizedX, actual.NormalizedX, 4);
            Assert.Equal(expected.NormalizedY, actual.NormalizedY, 4);
        }

        Assert.False(InputEventSerializer.TryDeserialize(new byte[5], out _));
        Assert.False(InputEventSerializer.TryDeserialize(new byte[InputEventSerializer.PacketSize], out _)); // Invalid type 0
    }

    [Fact]
    public void CoordinateMapper_MultiMonitorIncludingNegativeLeft_MapsAccuratelyTo65535()
    {
        // Two 1920x1080 monitors side-by-side: Left monitor at [-1920..0), Primary at [0..1920)
        var virtualDesktop = new VirtualDesktopBounds(-1920, 0, 3840, 1080);
        var leftMonitor = new MonitorInfo(1, "DISPLAY2", "Monitor 2", -1920, 0, 1920, 1080, false);
        var primaryMonitor = new MonitorInfo(0, "DISPLAY1", "Monitor 1", 0, 0, 1920, 1080, true);

        // Top-left corner of left monitor -> virtual (0, 0)
        var (lx0, ly0) = CoordinateMapper.MapToVirtualDesktop(0f, 0f, leftMonitor, virtualDesktop);
        Assert.Equal(0, lx0);
        Assert.Equal(0, ly0);

        // Bottom-right corner of primary monitor -> virtual (65535, 65535)
        var (px1, py1) = CoordinateMapper.MapToVirtualDesktop(1f, 1f, primaryMonitor, virtualDesktop);
        Assert.Equal(65535, px1);
        Assert.Equal(65535, py1);

        // Center of primary monitor -> ~75% across combined 3840 virtual width
        var (pcx, pcy) = CoordinateMapper.MapToVirtualDesktop(0.5f, 0.5f, primaryMonitor, virtualDesktop);
        Assert.InRange(pcx, 49000, 49300);
        Assert.InRange(pcy, 32600, 32900);
    }

    [Fact]
    public void Win32InputRecord_HasExactNativeSizeForProcessArchitecture()
    {
        int size = Marshal.SizeOf<Win32InputInjector.InputRecord>();
        int expected = IntPtr.Size == 8 ? 40 : 28;
        Assert.Equal(expected, size);
    }

    [Fact]
    public async Task EndToEnd_ViewerSendsMouseAndKeyboard_HostInjectsInFifoOrderAndReleasesOnDisconnect()
    {
        var (_, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();

        var hostOptions = new RemoteDeskOptions { DeviceName = "PC-INPUT-HOST", TcpControlPort = 0 };
        var viewerOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-INPUT-VIEWER",
            AllowLoopbackConnections = true,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };

        var stubNet = new TestNetworkStub();
        var spyInjector = new SpyInputInjector();

        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        await using var host = new HostBackgroundService(
            hostOptions,
            stubNet,
            hostHistory,
            new EmptyCaptureFactory(),
            spyInjector,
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

        var conn = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
        Assert.True(conn.Succeeded, conn.Message);
        var sessionId = conn.Session!.SessionId;

        await viewer.SendInputEventAsync(sessionId, new RemoteInputEvent(RemoteInputEventType.MouseMove, 0.3f, 0.4f));
        await viewer.SendInputEventAsync(sessionId, new RemoteInputEvent(RemoteInputEventType.MouseDown, 0.3f, 0.4f, RemoteMouseButton.Left));
        await viewer.SendInputEventAsync(sessionId, new RemoteInputEvent(RemoteInputEventType.MouseUp, 0.3f, 0.4f, RemoteMouseButton.Left));
        await viewer.SendInputEventAsync(sessionId, new RemoteInputEvent(RemoteInputEventType.KeyDown, VirtualKey: 0x41, ScanCode: 0x1E));
        await viewer.SendInputEventAsync(sessionId, new RemoteInputEvent(RemoteInputEventType.KeyUp, VirtualKey: 0x41, ScanCode: 0x1E));

        await spyInjector.WaitForCountAsync(5, TimeSpan.FromSeconds(5));

        var received = spyInjector.ReceivedEvents.ToArray();
        Assert.Equal(5, received.Length);
        Assert.Equal(RemoteInputEventType.MouseMove, received[0].EventType);
        Assert.Equal(RemoteInputEventType.MouseDown, received[1].EventType);
        Assert.Equal(RemoteMouseButton.Left, received[1].MouseButton);
        Assert.Equal(RemoteInputEventType.MouseUp, received[2].EventType);
        Assert.Equal(RemoteInputEventType.KeyDown, received[3].EventType);
        Assert.Equal((ushort)0x41, received[3].VirtualKey);
        Assert.Equal(RemoteInputEventType.KeyUp, received[4].EventType);

        await viewer.DisconnectAsync(sessionId);
        await spyInjector.WaitForReleaseAllAsync(TimeSpan.FromSeconds(5));
        Assert.True(spyInjector.ReleaseAllCount >= 1);
    }

    private (SqliteDeviceRepository Devices, SqliteConnectionHistoryRepository History) CreateTempRepositories()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"remotedesk_input_{Guid.NewGuid():N}.db");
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
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch
            {
                // Ignore
            }
        }

        TestSecurityFixtures.CleanupDirectories(_tempDirs);
    }

    private sealed class SpyInputInjector : IInputInjector
    {
        private readonly TaskCompletionSource _releaseTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _releaseAllCount;

        public ConcurrentQueue<RemoteInputEvent> ReceivedEvents { get; } = new();
        public int ReleaseAllCount => Volatile.Read(ref _releaseAllCount);

        public void Inject(in RemoteInputEvent inputEvent, MonitorInfo? activeMonitor)
        {
            ReceivedEvents.Enqueue(inputEvent);
        }

        public void ReleaseAllHeldInputs()
        {
            Interlocked.Increment(ref _releaseAllCount);
            _releaseTcs.TrySetResult();
        }

        public async Task WaitForCountAsync(int expectedCount, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (ReceivedEvents.Count >= expectedCount)
                {
                    return;
                }

                await Task.Delay(20);
            }

            throw new TimeoutException($"Timed out waiting for {expectedCount} input events (received {ReceivedEvents.Count}).");
        }

        public Task WaitForReleaseAllAsync(TimeSpan timeout) => _releaseTcs.Task.WaitAsync(timeout);
    }

    private sealed class EmptyCaptureFactory : IScreenCaptureFactory
    {
        public IReadOnlyList<MonitorDescriptor> GetMonitors() => Array.Empty<MonitorDescriptor>();
        public IScreenCaptureSession CreateCaptureSession(int monitorIndex, int targetFps) => throw new NotSupportedException();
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
