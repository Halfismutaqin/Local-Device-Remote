using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Models;
using RemoteDesk.Host.Capture;
using RemoteDesk.Network.Transport;

namespace RemoteDesk.Host.Video;

/// <summary>
/// Non-blocking Host streaming pipeline: Capture (WGC) -> Bounded(1, DropOldest) Channel -> H.264 MFT Encoder -> FrameStream.
/// </summary>
public sealed class HostVideoStreamPipeline : IAsyncDisposable
{
    private readonly IScreenCaptureFactory _captureFactory;
    private readonly FrameStream _frameStream;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _configLock = new(1, 1);

    private readonly Channel<CapturedFrame> _frameChannel = Channel.CreateBounded<CapturedFrame>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly MediaFoundationH264Encoder _encoder = new();
    private CancellationTokenSource? _cts;
    private Task? _encodeLoopTask;
    private IScreenCaptureSession? _captureSession;
    private MonitorInfo? _activeMonitor;
    private VideoQualityPreset _quality = VideoQualityPreset.Balanced;
    private int _activeMonitorIndex;
    private bool _streamEnabled = true;
    private int _disposed;
    private long _capturedFrameCounter;
    private CancellationTokenSource? _wgcWatchdogCts;

    public MonitorInfo? ActiveMonitor => Volatile.Read(ref _activeMonitor);
    public event EventHandler<Exception>? StreamWriteFailed;

    public HostVideoStreamPipeline(
        IScreenCaptureFactory captureFactory,
        FrameStream frameStream,
        ILogger logger)
    {
        _captureFactory = captureFactory;
        _frameStream = frameStream;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken sessionToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);

        await StartMonitorCaptureAsync(_activeMonitorIndex, _cts.Token).ConfigureAwait(false);
        _encodeLoopTask = Task.Run(() => EncodeAndSendLoopAsync(_cts.Token), _cts.Token);
    }

    public async Task ApplyConfigAsync(StreamConfigPayload config, CancellationToken cancellationToken)
    {
        await _configLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool monitorChanged = config.MonitorIndex != _activeMonitorIndex;
            bool qualityChanged = config.Quality != _quality;

            _quality = config.Quality;
            _streamEnabled = config.StreamEnabled;

            var (_, targetFps, _) = VideoQualityProfiles.GetProfile(_quality);

            if (monitorChanged)
            {
                _activeMonitorIndex = Math.Max(0, config.MonitorIndex);
                await StartMonitorCaptureAsync(_activeMonitorIndex, cancellationToken).ConfigureAwait(false);
            }
            else if (config.RequestMonitorRefresh)
            {
                await RefreshMonitorListAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (_captureSession is not null)
            {
                _captureSession.TargetFps = targetFps;
            }

            if (qualityChanged || config.RequestKeyFrame || monitorChanged)
            {
                _encoder.RequestKeyFrame();
            }

            _logger.LogInformation(
                "Updated Host video stream config (Quality={Quality}, Monitor={Monitor}, Enabled={Enabled})",
                _quality,
                _activeMonitorIndex,
                _streamEnabled);
        }
        finally
        {
            _configLock.Release();
        }
    }

    private async Task StartMonitorCaptureAsync(int requestedMonitorIndex, CancellationToken cancellationToken)
    {
        StopCaptureSession();

        var monitors = _captureFactory.GetMonitors();
        if (monitors.Count == 0)
        {
            _logger.LogWarning("No active monitors found for Host screen capture.");
            return;
        }

        _activeMonitorIndex = requestedMonitorIndex >= 0 && requestedMonitorIndex < monitors.Count
            ? requestedMonitorIndex
            : 0;

        var (_, targetFps, _) = VideoQualityProfiles.GetProfile(_quality);
        var session = _captureFactory.CreateCaptureSession(_activeMonitorIndex, targetFps);

        try
        {
            session.FrameArrived += OnCapturedFrameArrived;
            session.Start();
            _captureSession = session;
            Volatile.Write(ref _activeMonitor, session.Monitor);
        }
        catch (Exception ex) when (session is WindowsGraphicsCaptureSession)
        {
            session.FrameArrived -= OnCapturedFrameArrived;
            session.Dispose();

            _logger.LogWarning(ex, "WGC Start() failed on monitor {Index}; falling back to GDI capture.", _activeMonitorIndex);
            var fallback = new GdiFallbackCaptureSession(monitors[_activeMonitorIndex], targetFps, _logger);
            fallback.FrameArrived += OnCapturedFrameArrived;
            fallback.Start();
            _captureSession = fallback;
            Volatile.Write(ref _activeMonitor, fallback.Monitor);
        }

        var monitorPayload = TransportPayloadSerializer.SerializeJson(new MonitorListPayload
        {
            Monitors = monitors.Select(m => m.Info).ToList(),
            ActiveMonitorIndex = _activeMonitorIndex,
            CaptureBackend = _captureSession.BackendName
        });

        await _frameStream.WriteFrameAsync(FrameType.MonitorList, monitorPayload, cancellationToken).ConfigureAwait(false);

        // Watchdog: if WGC produces 0 frames within 2.5 seconds (e.g., Windows 10 WGC stuck after prior disconnect),
        // automatically switch to GDI capture so Viewer NEVER stays stuck on a black screen.
        if (_captureSession is WindowsGraphicsCaptureSession)
        {
            var baselineCount = Interlocked.Read(ref _capturedFrameCounter);
            var monitorSnapshot = monitors[_activeMonitorIndex];
            var monitorIdxSnapshot = _activeMonitorIndex;
            _wgcWatchdogCts?.Cancel();
            _wgcWatchdogCts?.Dispose();
            _wgcWatchdogCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var wdToken = _wgcWatchdogCts.Token;
            _ = Task.Run(() => RunWgcStartupWatchdogAsync(baselineCount, monitorSnapshot, monitorIdxSnapshot, wdToken), wdToken);
        }
    }

    private async Task RunWgcStartupWatchdogAsync(
        long baselineFrameCount,
        MonitorDescriptor monitor,
        int monitorIndex,
        CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(2500), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (Interlocked.Read(ref _capturedFrameCounter) > baselineFrameCount)
            {
                return; // WGC is healthy and producing frames
            }

            await _configLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_captureSession is not WindowsGraphicsCaptureSession || Interlocked.Read(ref _capturedFrameCounter) > baselineFrameCount)
                {
                    return;
                }

                _logger.LogWarning("WGC produced 0 frames within 2.5s on monitor {Index}; automatically switching to GDI capture to prevent black screen.", monitorIndex);
                StopCaptureSession();

                var (_, targetFps, _) = VideoQualityProfiles.GetProfile(_quality);
                var fallback = new GdiFallbackCaptureSession(monitor, targetFps, _logger);
                fallback.FrameArrived += OnCapturedFrameArrived;
                fallback.Start();
                _captureSession = fallback;
                Volatile.Write(ref _activeMonitor, fallback.Monitor);
                _encoder.RequestKeyFrame();

                var monitors = _captureFactory.GetMonitors();
                var monitorPayload = TransportPayloadSerializer.SerializeJson(new MonitorListPayload
                {
                    Monitors = monitors.Select(m => m.Info).ToList(),
                    ActiveMonitorIndex = _activeMonitorIndex,
                    CaptureBackend = fallback.BackendName
                });
                await _frameStream.WriteFrameAsync(FrameType.MonitorList, monitorPayload, ct).ConfigureAwait(false);
            }
            finally
            {
                _configLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown or monitor switch
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WGC startup watchdog exited.");
        }
    }

    private async Task RefreshMonitorListAsync(CancellationToken cancellationToken)
    {
        var monitors = _captureFactory.GetMonitors();
        if (monitors.Count == 0)
        {
            return;
        }

        // If previously active monitor was unplugged, switch back safely to primary monitor (0)
        if (_activeMonitorIndex >= monitors.Count)
        {
            await StartMonitorCaptureAsync(0, cancellationToken).ConfigureAwait(false);
            return;
        }

        var monitorPayload = TransportPayloadSerializer.SerializeJson(new MonitorListPayload
        {
            Monitors = monitors.Select(m => m.Info).ToList(),
            ActiveMonitorIndex = _activeMonitorIndex,
            CaptureBackend = _captureSession?.BackendName ?? "Windows Graphics Capture"
        });

        await _frameStream.WriteFrameAsync(FrameType.MonitorList, monitorPayload, cancellationToken).ConfigureAwait(false);
    }

    private void OnCapturedFrameArrived(object? sender, CapturedFrame frame)
    {
        if (!_streamEnabled || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _capturedFrameCounter);
        _frameChannel.Writer.TryWrite(frame);
    }

    private async Task EncodeAndSendLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var frame in _frameChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!_streamEnabled)
                {
                    continue;
                }

                IReadOnlyList<EncodedH264Packet> packets;
                try
                {
                    var (bitrateBps, targetFps, _) = VideoQualityProfiles.GetProfile(_quality);
                    _encoder.Configure(frame.Width, frame.Height, targetFps, bitrateBps);

                    packets = _encoder.EncodeBgraFrame(
                        frame.BgraPixels,
                        frame.Stride,
                        frame.Width,
                        frame.Height,
                        frame.TimestampMs);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Transient H.264 encode error; resetting encoder and continuing stream.");
                    _encoder.Reset();
                    continue;
                }

                foreach (var packet in packets)
                {
                    var wireBytes = VideoFrameSerializer.Serialize(
                        packet.Width,
                        packet.Height,
                        packet.TimestampMs,
                        packet.IsKeyFrame,
                        packet.Data);

                    using var writeTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    writeTimeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
                    await _frameStream.WriteFrameAsync(FrameType.VideoFrame, wireBytes, writeTimeoutCts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Host H.264 video stream pipeline stopped.");
            StreamWriteFailed?.Invoke(this, ex);
        }
    }

    private void StopCaptureSession()
    {
        if (_captureSession is not null)
        {
            _captureSession.FrameArrived -= OnCapturedFrameArrived;
            _captureSession.Stop();
            _captureSession.Dispose();
            _captureSession = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopCaptureSession();
        try { _wgcWatchdogCts?.Cancel(); _wgcWatchdogCts?.Dispose(); } catch { }
        _wgcWatchdogCts = null;
        _frameChannel.Writer.TryComplete();

        if (_cts is not null)
        {
            try
            {
                await _cts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore
            }
        }

        if (_encodeLoopTask is not null)
        {
            try
            {
                await _encodeLoopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore
            }
        }

        _encoder.Dispose();
        _cts?.Dispose();
        _configLock.Dispose();
    }
}
