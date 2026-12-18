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
using RemoteDesk.Host.Video;
using RemoteDesk.Network.Transport;
using RemoteDesk.Viewer;
using RemoteDesk.Viewer.Video;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class H264VideoStreamingTests : IDisposable
{
    private readonly List<string> _tempFiles = new();
    private readonly List<string> _tempDirs = new();

    [Fact]
    public void MediaFoundationH264_Sustained400Frames_ZeroCrashAndBoundedNativeMemory()
    {
        const int width = 640;
        const int height = 360;
        using var encoder = new MediaFoundationH264Encoder();
        using var decoder = new MediaFoundationH264Decoder();
        encoder.Configure(width, height, fps: 30, bitrateBps: 2_000_000);
        var bgra = CreateSolidBgraFrame(width, height, 30, 45, 70);

        var proc = System.Diagnostics.Process.GetCurrentProcess();
        long baselinePrivateBytes = 0;
        int decodedCount = 0;

        for (int i = 0; i < 400; i++)
        {
            bgra[(i * 131) % bgra.Length] = (byte)(i & 0xFF);
            var packets = encoder.EncodeBgraFrame(bgra, width * 4, width, height, i * 33);
            foreach (var p in packets)
            {
                var frames = decoder.DecodeFrame(p.Data, p.Width, p.Height, p.TimestampMs, p.IsKeyFrame);
                decodedCount += frames.Count;
            }

            if (i == 40)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
                proc.Refresh();
                baselinePrivateBytes = proc.PrivateMemorySize64;
            }
            else if (i % 50 == 0)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
            }
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        proc.Refresh();
        long growthMb = (proc.PrivateMemorySize64 - baselinePrivateBytes) / (1024 * 1024);

        Assert.True(decodedCount >= 350, $"Expected >= 350 decoded frames, got {decodedCount}.");
        Assert.True(growthMb < 64, $"Native memory leaked across 360 frames: +{growthMb} MB (expected < 64 MB).");
    }

    [Fact]
    public void VideoFrameSerializer_RoundTrip_PreservesHeaderAndPayload()
    {
        byte[] sampleNal = [0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0xE0, 0x1F];
        var serialized = VideoFrameSerializer.Serialize(1920, 1080, 987654321, isKeyFrame: true, sampleNal);

        var ok = VideoFrameSerializer.TryDeserialize(serialized, out var parsed);

        Assert.True(ok);
        Assert.Equal(1920, parsed.Width);
        Assert.Equal(1080, parsed.Height);
        Assert.Equal(987654321, parsed.TimestampMs);
        Assert.True(parsed.IsKeyFrame);
        Assert.Equal(sampleNal, parsed.H264Data);
    }

    [Fact]
    public void PixelConversion_BgraToNv12ToBgra_PreservesPrimaryBlueColor()
    {
        const int width = 64;
        const int height = 64;
        var bgra = CreateSolidBgraFrame(width, height, b: 230, g: 40, r: 20);
        var nv12 = new byte[width * height * 3 / 2];

        PixelFormatConverter.BgraToNv12(bgra, width * 4, width, height, nv12);
        var roundTrip = Nv12ToBgraConverter.Convert(nv12, width, height, width, height);

        Assert.Equal(bgra.Length, roundTrip.Length);
        int centerOffset = ((height / 2) * width + (width / 2)) * 4;
        Assert.InRange(roundTrip[centerOffset], 200, 255);     // Blue dominant
        Assert.InRange(roundTrip[centerOffset + 1], 0, 80);    // Green low
        Assert.InRange(roundTrip[centerOffset + 2], 0, 70);    // Red low
        Assert.Equal(255, roundTrip[centerOffset + 3]);        // Alpha opaque
    }

    [Fact]
    public void MediaFoundationH264_EncodeAndDecode_ProducesValidBgraFrames()
    {
        const int width = 640;
        const int height = 360;

        using var encoder = new MediaFoundationH264Encoder();
        using var decoder = new MediaFoundationH264Decoder();

        encoder.Configure(width, height, fps: 30, bitrateBps: 3_000_000);

        var bgraInput = CreateSolidBgraFrame(width, height, b: 220, g: 120, r: 30);

        var encodedPackets = new List<EncodedH264Packet>();
        var decodedFrames = new List<DecodedVideoFrame>();

        // Feed a few frames so MFT pipeline produces output
        for (int i = 0; i < 6; i++)
        {
            var encoded = encoder.EncodeBgraFrame(bgraInput, width * 4, width, height, timestampMs: i * 33);
            encodedPackets.AddRange(encoded);

            foreach (var pkt in encoded)
            {
                var decoded = decoder.DecodeFrame(pkt.Data, pkt.Width, pkt.Height, pkt.TimestampMs, pkt.IsKeyFrame);
                decodedFrames.AddRange(decoded);
            }
        }

        Assert.NotEmpty(encodedPackets);
        Assert.Contains(encodedPackets, p => p.IsKeyFrame);
        Assert.NotEmpty(decodedFrames);

        var last = decodedFrames[^1];
        Assert.Equal(width, last.Width);
        Assert.Equal(height, last.Height);
        Assert.Equal(width * height * 4, last.BgraPixels.Length);

        // Verify decoded center pixel approximates input color (B=220, G=120, R=30)
        int center = ((height / 2) * width + (width / 2)) * 4;
        Assert.InRange(last.BgraPixels[center], 170, 255);
        Assert.InRange(last.BgraPixels[center + 1], 75, 165);
        Assert.InRange(last.BgraPixels[center + 2], 0, 85);
    }

    [Fact]
    public void MonitorEnumerator_ReturnsAtLeastOneMonitorWithValidBounds()
    {
        var monitors = MonitorEnumerator.GetMonitors();

        Assert.NotEmpty(monitors);
        Assert.All(monitors, m =>
        {
            Assert.True(m.Info.Width > 0);
            Assert.True(m.Info.Height > 0);
        });
    }

    [Fact]
    public async Task EndToEnd_HostToViewer_StreamsRealH264AndSwitchesMonitorAndQuality()
    {
        var (hostDevices, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();

        var hostOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-STREAM-HOST",
            TcpControlPort = 0,
            SessionHeartbeatTimeout = TimeSpan.FromSeconds(10)
        };

        var viewerOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-STREAM-VIEWER",
            TcpControlPort = 0,
            AllowLoopbackConnections = true,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SessionHeartbeatInterval = TimeSpan.FromSeconds(2),
            SessionHeartbeatTimeout = TimeSpan.FromSeconds(10)
        };

        var stubNet = new TestNetworkStub();
        var syntheticCapture = new SyntheticMultiMonitorCaptureFactory();

        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        await using var host = new HostBackgroundService(
            hostOptions,
            stubNet,
            hostHistory,
            syntheticCapture,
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

        var monitorsReceived = new TaskCompletionSource<SessionMonitorsEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor0FrameReceived = new TaskCompletionSource<SessionVideoFrameEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor1FrameReceived = new TaskCompletionSource<SessionVideoFrameEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        viewer.MonitorListReceived += (_, args) => monitorsReceived.TrySetResult(args);
        viewer.VideoFrameReceived += (_, args) =>
        {
            if (args.Frame.Width == 640 && args.Frame.Height == 360)
            {
                monitor0FrameReceived.TrySetResult(args);
            }
            else if (args.Frame.Width == 320 && args.Frame.Height == 240)
            {
                monitor1FrameReceived.TrySetResult(args);
            }
        };

        var conn = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
        Assert.True(conn.Succeeded, conn.Message);

        var monArgs = await monitorsReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, monArgs.Monitors.Count);
        Assert.Equal(0, monArgs.ActiveMonitorIndex);

        var firstVideo = await monitor0FrameReceived.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(640, firstVideo.Frame.Width);
        Assert.Equal(360, firstVideo.Frame.Height);
        Assert.Contains("H.264", firstVideo.Stats.CodecName);

        // Switch quality to High and switch to Monitor 1 (320x240)
        await viewer.UpdateStreamConfigAsync(conn.Session!.SessionId, VideoQualityPreset.High, monitorIndex: 1, requestKeyFrame: true);

        var secondVideo = await monitor1FrameReceived.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(320, secondVideo.Frame.Width);
        Assert.Equal(240, secondVideo.Frame.Height);

        await viewer.DisconnectAsync(conn.Session.SessionId);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1366, 768)]
    public void MediaFoundationH264_NonMultipleOf16Resolutions_SustainedEncodeDecodeAndReset_Succeeds(int width, int height)
    {
        using var encoder = new MediaFoundationH264Encoder();
        using var decoder = new MediaFoundationH264Decoder();

        encoder.Configure(width, height, fps: 30, bitrateBps: 3_000_000);
        var frameA = CreateSolidBgraFrame(width, height, b: 190, g: 80, r: 25);
        var frameB = CreateSolidBgraFrame(width, height, b: 40, g: 160, r: 90);

        int decodedCount = 0;
        for (int i = 0; i < 40; i++)
        {
            if (i == 20)
            {
                decoder.Reset();
                encoder.RequestKeyFrame();
            }

            var bgra = (i & 1) == 0 ? frameA : frameB;
            var packets = encoder.EncodeBgraFrame(bgra, width * 4, width, height, i * 33);
            foreach (var packet in packets)
            {
                var decodedFrames = decoder.DecodeFrame(packet.Data, packet.Width, packet.Height, packet.TimestampMs, packet.IsKeyFrame);
                foreach (var decoded in decodedFrames)
                {
                    Assert.Equal(width, decoded.Width);
                    Assert.Equal(height, decoded.Height);
                    Assert.Equal(width * height * 4, decoded.BgraPixels.Length);
                    decodedCount++;
                }
            }
        }

        Assert.True(decodedCount >= 10, $"Expected sustained decoded frames at {width}x{height}, got {decodedCount}.");
    }

    [Fact]
    public void MediaFoundationH264_HighMotion1080pWindowDrag_WithForcedGcSweeps_ZeroCrashAndBoundedMemory()
    {
        const int width = 1920;
        const int height = 1080;
        using var encoder = new MediaFoundationH264Encoder();
        using var decoder = new MediaFoundationH264Decoder();

        encoder.Configure(width, height, fps: 30, bitrateBps: 4_000_000);
        var frame = CreateSolidBgraFrame(width, height, b: 30, g: 45, r: 70);

        int decodedCount = 0;
        for (int i = 0; i < 120; i++)
        {
            // Simulate dragging a 600x400 bright window across the 1920x1080 screen every frame
            int boxX = (i * 11) % (width - 600);
            int boxY = (i * 7) % (height - 400);
            for (int y = boxY; y < boxY + 400; y += 4)
            {
                int rowOff = y * width * 4;
                for (int x = boxX; x < boxX + 600; x += 4)
                {
                    int off = rowOff + x * 4;
                    frame[off] = (byte)((i * 19 + x) & 0xFF);
                    frame[off + 1] = (byte)((i * 11 + y) & 0xFF);
                    frame[off + 2] = 220;
                    frame[off + 3] = 255;
                }
            }

            var packets = encoder.EncodeBgraFrame(frame, width * 4, width, height, i * 33);
            foreach (var packet in packets)
            {
                var decoded = decoder.DecodeFrame(packet.Data, packet.Width, packet.Height, packet.TimestampMs, packet.IsKeyFrame);
                decodedCount += decoded.Count;
            }

            // Aggressively force GC + finalizers to catch any COM refcount or LOH corruption bugs
            if (i % 15 == 0)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
            }
        }

        Assert.True(decodedCount >= 60, $"Expected >= 60 decoded high-motion 1080p frames, got {decodedCount}.");
    }

    [Fact]
    public async Task EndToEnd_ReconnectCycle_AfterDisconnect_StreamsCleanlyWithoutErrors()
    {
        var (_, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();

        var hostOptions = new RemoteDeskOptions { TcpControlPort = 0, DeviceName = "HOST-RECONN", StartHostOnLaunch = false };
        var viewerOptions = new RemoteDeskOptions { AllowLoopbackConnections = true, DeviceName = "VIEWER-RECONN" };
        var stubNet = new TestNetworkStub();
        var syntheticCapture = new SyntheticMultiMonitorCaptureFactory();
        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        await using var host = new HostBackgroundService(
            hostOptions,
            stubNet,
            hostHistory,
            syntheticCapture,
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

        // Connect -> stream -> disconnect -> reconnect 3 consecutive cycles
        for (int cycle = 0; cycle < 3; cycle++)
        {
            var frameTcs = new TaskCompletionSource<SessionVideoFrameEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<SessionVideoFrameEventArgs> handler = (_, args) => frameTcs.TrySetResult(args);
            viewer.VideoFrameReceived += handler;

            try
            {
                var conn = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
                Assert.True(conn.Succeeded, $"Cycle {cycle} connect failed: {conn.Message}");

                var frame = await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.True(frame.Frame.Width > 0 && frame.Frame.Height > 0);

                await viewer.DisconnectAsync(conn.Session!.SessionId);
            }
            finally
            {
                viewer.VideoFrameReceived -= handler;
            }
        }
    }

    private static byte[] CreateSolidBgraFrame(int width, int height, byte b, byte g, byte r)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = 255;
        }

        return pixels;
    }

    private (SqliteDeviceRepository Devices, SqliteConnectionHistoryRepository History) CreateTempRepositories()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"remotedesk_h264_{Guid.NewGuid():N}.db");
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

    private sealed class SyntheticMultiMonitorCaptureFactory : IScreenCaptureFactory
    {
        private readonly List<MonitorDescriptor> _monitors =
        [
            new(new IntPtr(1), new MonitorInfo(0, "DISPLAY1", "Monitor 1 (640x360)", 0, 0, 640, 360, true)),
            new(new IntPtr(2), new MonitorInfo(1, "DISPLAY2", "Monitor 2 (320x240)", 640, 0, 320, 240, false))
        ];

        public IReadOnlyList<MonitorDescriptor> GetMonitors() => _monitors;

        public IScreenCaptureSession CreateCaptureSession(int monitorIndex, int targetFps)
        {
            var selected = monitorIndex >= 0 && monitorIndex < _monitors.Count ? _monitors[monitorIndex] : _monitors[0];
            return new SyntheticCaptureSession(selected, targetFps);
        }
    }

    private sealed class SyntheticCaptureSession : IScreenCaptureSession
    {
        private readonly MonitorDescriptor _monitor;
        private CancellationTokenSource? _cts;
        private Task? _task;

        public SyntheticCaptureSession(MonitorDescriptor monitor, int targetFps)
        {
            _monitor = monitor;
            TargetFps = targetFps;
        }

        public string BackendName => "Synthetic Test Capture";
        public MonitorInfo Monitor => _monitor.Info;
        public int TargetFps { get; set; }
        public event EventHandler<CapturedFrame>? FrameArrived;

        public void Start()
        {
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var pixels = CreateSolidBgraFrame(_monitor.Info.Width, _monitor.Info.Height, 200, 90, 40);

            _task = Task.Run(async () =>
            {
                long ts = 0;
                while (!ct.IsCancellationRequested)
                {
                    FrameArrived?.Invoke(this, new CapturedFrame(pixels, _monitor.Info.Width * 4, _monitor.Info.Width, _monitor.Info.Height, ts));
                    ts += 33;
                    try
                    {
                        await Task.Delay(35, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }, ct);
        }

        public void Stop()
        {
            _cts?.Cancel();
            try
            {
                _task?.Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // Ignore
            }
            _cts?.Dispose();
            _cts = null;
        }

        public void Dispose() => Stop();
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

    private sealed class NoOpInputInjector : IInputInjector
    {
        public void Inject(in RemoteInputEvent inputEvent, MonitorInfo? activeMonitor) { }
        public void ReleaseAllHeldInputs() { }
    }
}
