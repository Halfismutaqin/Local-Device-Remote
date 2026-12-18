using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Models;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace RemoteDesk.Host.Capture;

/// <summary>
/// Free-threaded Windows Graphics Capture (WGC) session capturing a monitor via Direct3D11 without touching the UI thread.
/// </summary>
public sealed class WindowsGraphicsCaptureSession : IScreenCaptureSession
{
    private static readonly Guid IidGraphicsCaptureItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
    private static readonly Guid IidDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");

    private readonly MonitorDescriptor _monitor;
    private readonly ILogger _logger;
    private readonly object _sync = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private ID3D11Texture2D? _stagingTexture;
    private IDirect3DDevice? _winrtDevice;
    private GraphicsCaptureItem? _captureItem;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;

    private SizeInt32 _lastSize;
    private long _lastEmittedMs = -1000;
    private int _targetFps;
    private bool _running;
    private bool _disposed;
    private readonly byte[]?[] _captureRing = new byte[2][];
    private int _captureRingIndex;
    private int _captureRingBytes;
    private CapturedFrame? _lastCapturedFrame;
    private CancellationTokenSource? _keepAliveCts;
    private int _emittedFrameCount;

    public WindowsGraphicsCaptureSession(MonitorDescriptor monitor, int targetFps, ILogger logger)
    {
        _monitor = monitor;
        _targetFps = Math.Clamp(targetFps, 5, 60);
        _logger = logger;
    }

    public string BackendName => "Windows Graphics Capture (WGC)";
    public MonitorInfo Monitor => _monitor.Info;

    public int TargetFps
    {
        get => Volatile.Read(ref _targetFps);
        set => Volatile.Write(ref _targetFps, Math.Clamp(value, 5, 60));
    }

    public event EventHandler<CapturedFrame>? FrameArrived;

    public void Start()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running)
            {
                return;
            }

            if (!GraphicsCaptureSession.IsSupported())
            {
                throw new PlatformNotSupportedException("Windows Graphics Capture is not supported on this system.");
            }

            D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1],
                out _d3dDevice,
                out _d3dContext).CheckError();

            using var dxgiDevice = _d3dDevice!.QueryInterface<IDXGIDevice>();
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var winrtDevicePtr));
            try
            {
                _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(winrtDevicePtr);
            }
            finally
            {
                Marshal.Release(winrtDevicePtr);
            }

            _captureItem = CreateCaptureItemForMonitor(_monitor.Handle);
            _lastSize = _captureItem.Size;

            _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                _lastSize);

            _framePool.FrameArrived += OnWgcFrameArrived;

            _session = _framePool.CreateCaptureSession(_captureItem);
            _session.IsCursorCaptureEnabled = true;
            _session.StartCapture();
            _running = true;
            _emittedFrameCount = 0;
            _lastCapturedFrame = null;

            _keepAliveCts = new CancellationTokenSource();
            _ = Task.Run(() => KeepAliveLoopAsync(_keepAliveCts.Token));

            _logger.LogInformation(
                "Started Windows Graphics Capture on {Monitor} ({Width}x{Height} @ {Fps} FPS)",
                _monitor.Info.FriendlyName,
                _lastSize.Width,
                _lastSize.Height,
                TargetFps);
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _running = false;

            try
            {
                _keepAliveCts?.Cancel();
                _keepAliveCts?.Dispose();
            }
            catch
            {
                // Ignore
            }
            _keepAliveCts = null;
            _lastCapturedFrame = null;

            if (_framePool is not null)
            {
                _framePool.FrameArrived -= OnWgcFrameArrived;
            }

            _session?.Dispose();
            _session = null;

            _framePool?.Dispose();
            _framePool = null;

            _captureItem = null;
            _winrtDevice?.Dispose();
            _winrtDevice = null;

            _stagingTexture?.Dispose();
            _stagingTexture = null;

            _d3dContext?.Dispose();
            _d3dContext = null;

            _d3dDevice?.Dispose();
            _d3dDevice = null;
        }
    }

    private void OnWgcFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        CapturedFrame? captured = null;

        try
        {
            lock (_sync)
            {
                if (!_running || _disposed || _d3dDevice is null || _d3dContext is null)
                {
                    return;
                }

                using var frame = sender.TryGetNextFrame();
                if (frame is null)
                {
                    return;
                }

                var contentSize = frame.ContentSize;
                if (contentSize.Width <= 0 || contentSize.Height <= 0)
                {
                    return;
                }

                if (contentSize.Width != _lastSize.Width || contentSize.Height != _lastSize.Height)
                {
                    _lastSize = contentSize;
                    _stagingTexture?.Dispose();
                    _stagingTexture = null;
                    sender.Recreate(_winrtDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _lastSize);
                    return;
                }

                long nowMs = _clock.ElapsedMilliseconds;
                int minIntervalMs = Math.Max(10, 1000 / Math.Max(1, TargetFps));
                if (nowMs - _lastEmittedMs < minIntervalMs)
                {
                    return;
                }

                _lastEmittedMs = nowMs;
                captured = CopySurfaceToBgra(frame.Surface, contentSize.Width, contentSize.Height, nowMs);
                _lastCapturedFrame = captured;
                Interlocked.Increment(ref _emittedFrameCount);
            }

            if (captured is not null)
            {
                FrameArrived?.Invoke(this, captured);
            }
        }
        catch (Exception ex)
        {
            // Never allow an exception to escape a native WinRT callback thread (causes 0xc0000409 fail-fast)
            _logger.LogDebug(ex, "Transient WGC frame callback error.");
        }
    }

    private async Task KeepAliveLoopAsync(CancellationToken ct)
    {
        try
        {
            // Startup burst (4x every 150ms) so H.264 MFT immediately flushes its first IDR keyframe even on a static desktop,
            // followed by 1 Hz idle refresh so reconnecting Viewers never wait on a black screen.
            for (int burst = 0; burst < 4 && !ct.IsCancellationRequested; burst++)
            {
                await Task.Delay(150, ct).ConfigureAwait(false);
                ReEmitLastFrameIfIdle(minIdleMs: 120);
            }

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                ReEmitLastFrameIfIdle(minIdleMs: 900);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop
        }
        catch
        {
            // Ignore
        }
    }

    private void ReEmitLastFrameIfIdle(long minIdleMs)
    {
        CapturedFrame? repeat = null;
        lock (_sync)
        {
            if (!_running || _disposed || _lastCapturedFrame is null)
            {
                return;
            }

            long nowMs = _clock.ElapsedMilliseconds;
            if (nowMs - _lastEmittedMs < minIdleMs)
            {
                return;
            }

            _lastEmittedMs = nowMs;
            var last = _lastCapturedFrame;
            repeat = new CapturedFrame(last.BgraPixels, last.Stride, last.Width, last.Height, nowMs);
        }

        if (repeat is not null)
        {
            try
            {
                FrameArrived?.Invoke(this, repeat);
            }
            catch
            {
                // Ignore
            }
        }
    }

    private unsafe CapturedFrame CopySurfaceToBgra(IDirect3DSurface surface, int width, int height, long timestampMs)
    {
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        var iidTex2D = typeof(ID3D11Texture2D).GUID;
        Marshal.ThrowExceptionForHR(access.GetInterface(ref iidTex2D, out var texPtr));

        using var sourceTexture = new ID3D11Texture2D(texPtr);
        var desc = sourceTexture.Description;

        if (_stagingTexture is null
            || _stagingTexture.Description.Width != desc.Width
            || _stagingTexture.Description.Height != desc.Height)
        {
            _stagingTexture?.Dispose();
            var stagingDesc = new Texture2DDescription
            {
                Width = desc.Width,
                Height = desc.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = desc.Format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None
            };
            _stagingTexture = _d3dDevice!.CreateTexture2D(stagingDesc);
        }

        _d3dContext!.CopyResource(_stagingTexture, sourceTexture);

        var mapped = _d3dContext.Map(_stagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int copyWidth = Math.Min(width, (int)desc.Width);
            int copyHeight = Math.Min(height, (int)desc.Height);
            int dstStride = copyWidth * 4;
            int requiredBytes = dstStride * copyHeight;
            var pixels = RentCaptureBuffer(requiredBytes);

            fixed (byte* dstBase = pixels)
            {
                byte* srcBase = (byte*)mapped.DataPointer;
                for (int row = 0; row < copyHeight; row++)
                {
                    Buffer.MemoryCopy(
                        srcBase + (row * mapped.RowPitch),
                        dstBase + (row * dstStride),
                        dstStride,
                        dstStride);
                }
            }

            return new CapturedFrame(pixels, dstStride, copyWidth, copyHeight, timestampMs);
        }
        finally
        {
            _d3dContext.Unmap(_stagingTexture, 0);
        }
    }

    private byte[] RentCaptureBuffer(int requiredBytes)
    {
        if (_captureRingBytes != requiredBytes)
        {
            for (int i = 0; i < _captureRing.Length; i++)
            {
                _captureRing[i] = new byte[requiredBytes];
            }

            _captureRingBytes = requiredBytes;
            _captureRingIndex = 0;
        }

        var buf = _captureRing[_captureRingIndex]!;
        _captureRingIndex = (_captureRingIndex + 1) % _captureRing.Length;
        return buf;
    }

    private static GraphicsCaptureItem CreateCaptureItemForMonitor(IntPtr hMonitor)
    {
        var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var iid = IidGraphicsCaptureItem;
        Marshal.ThrowExceptionForHR(interop.CreateForMonitor(hMonitor, ref iid, out var itemPtr));
        try
        {
            return MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            Marshal.Release(itemPtr);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
    }

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);

        [PreserveSig]
        int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
    }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig]
        int GetInterface(ref Guid iid, out IntPtr p);
    }
}
