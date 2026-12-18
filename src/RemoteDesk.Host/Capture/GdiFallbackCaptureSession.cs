using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Host.Capture;

/// <summary>
/// Automatic GDI fallback capture session with live Windows cursor drawing (GetCursorInfo + DrawIconEx)
/// and pooled BGRA ring buffers (zero per-frame LOH churn).
/// </summary>
public sealed class GdiFallbackCaptureSession : IScreenCaptureSession
{
    private const int Srccopy = 0x00CC0020;
    private const int CaptureBlt = 0x40000000;
    private const uint DibRgbColors = 0;
    private const int CursorShowing = 0x00000001;
    private const uint DiNormal = 0x0003;

    private readonly MonitorDescriptor _monitor;
    private readonly ILogger _logger;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly byte[]?[] _captureRing = new byte[2][];
    private int _captureRingIndex;
    private int _captureRingBytes;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private int _targetFps;

    public GdiFallbackCaptureSession(MonitorDescriptor monitor, int targetFps, ILogger logger)
    {
        _monitor = monitor;
        _targetFps = Math.Clamp(targetFps, 5, 60);
        _logger = logger;
    }

    public string BackendName => "GDI Capture (Cursor Aktif)";
    public MonitorInfo Monitor => _monitor.Info;

    public int TargetFps
    {
        get => Volatile.Read(ref _targetFps);
        set => Volatile.Write(ref _targetFps, Math.Clamp(value, 5, 60));
    }

    public event EventHandler<CapturedFrame>? FrameArrived;

    public void Start()
    {
        if (_cts is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => CaptureLoopAsync(_cts.Token), _cts.Token);
        _logger.LogInformation("Started GDI fallback capture on {Monitor}", _monitor.Info.FriendlyName);
    }

    public void Stop()
    {
        if (_cts is null)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            _loopTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore
        }

        _cts.Dispose();
        _cts = null;
        _loopTask = null;
    }

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var startMs = _clock.ElapsedMilliseconds;
            try
            {
                var frame = CaptureOnce(startMs);
                if (frame is not null)
                {
                    FrameArrived?.Invoke(this, frame);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Transient GDI capture error.");
            }

            int intervalMs = Math.Max(16, 1000 / Math.Max(1, TargetFps));
            int elapsed = (int)(_clock.ElapsedMilliseconds - startMs);
            int delay = Math.Max(5, intervalMs - elapsed);
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private CapturedFrame? CaptureOnce(long timestampMs)
    {
        int width = _monitor.Info.Width;
        int height = _monitor.Info.Height;
        int left = _monitor.Info.Left;
        int top = _monitor.Info.Top;

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;

        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;

        try
        {
            memDc = CreateCompatibleDC(screenDc);
            hBitmap = CreateCompatibleBitmap(screenDc, width, height);
            oldBitmap = SelectObject(memDc, hBitmap);

            if (!BitBlt(memDc, 0, 0, width, height, screenDc, left, top, Srccopy | CaptureBlt))
            {
                return null;
            }

            // Draw the real live Windows cursor onto the captured frame (just like AnyDesk)
            DrawLiveCursor(memDc, left, top, width, height);

            var bmi = new BitmapInfoHeader
            {
                BiSize = Marshal.SizeOf<BitmapInfoHeader>(),
                BiWidth = width,
                BiHeight = -height, // Top-down BGRA
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = 0
            };

            var pixels = RentCaptureBuffer(width * height * 4);
            if (GetDIBits(memDc, hBitmap, 0, (uint)height, pixels, ref bmi, DibRgbColors) == 0)
            {
                return null;
            }

            return new CapturedFrame(pixels, width * 4, width, height, timestampMs);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static void DrawLiveCursor(IntPtr memDc, int monitorLeft, int monitorTop, int monitorWidth, int monitorHeight)
    {
        try
        {
            var cursorInfo = new CursorInfo { CbSize = Marshal.SizeOf<CursorInfo>() };
            if (!GetCursorInfo(ref cursorInfo) || (cursorInfo.Flags & CursorShowing) == 0 || cursorInfo.HCursor == IntPtr.Zero)
            {
                return;
            }

            int x = cursorInfo.PtScreenPos.X - monitorLeft;
            int y = cursorInfo.PtScreenPos.Y - monitorTop;

            if (x < -64 || y < -64 || x > monitorWidth + 64 || y > monitorHeight + 64)
            {
                return;
            }

            IntPtr hIcon = CopyIcon(cursorInfo.HCursor);
            if (hIcon == IntPtr.Zero)
            {
                DrawIconEx(memDc, x, y, cursorInfo.HCursor, 0, 0, 0, IntPtr.Zero, DiNormal);
                return;
            }

            try
            {
                if (GetIconInfo(hIcon, out var iconInfo))
                {
                    try
                    {
                        x -= iconInfo.XHotspot;
                        y -= iconInfo.YHotspot;
                    }
                    finally
                    {
                        if (iconInfo.HbmMask != IntPtr.Zero) DeleteObject(iconInfo.HbmMask);
                        if (iconInfo.HbmColor != IntPtr.Zero) DeleteObject(iconInfo.HbmColor);
                    }
                }

                DrawIconEx(memDc, x, y, hIcon, 0, 0, 0, IntPtr.Zero, DiNormal);
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
        catch
        {
            // Never fail screen capture due to transient cursor query error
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

    public void Dispose() => Stop();

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo pci);
    [DllImport("user32.dll")] private static extern IntPtr CopyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out IconInfo piconinfo);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines, [Out] byte[] lpvBits, ref BitmapInfoHeader lpbi, uint uUsage);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int CbSize;
        public int Flags;
        public IntPtr HCursor;
        public PointStruct PtScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool FIcon;
        public int XHotspot;
        public int YHotspot;
        public IntPtr HbmMask;
        public IntPtr HbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int BiSize;
        public int BiWidth;
        public int BiHeight;
        public short BiPlanes;
        public short BiBitCount;
        public int BiCompression;
        public int BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public int BiClrUsed;
        public int BiClrImportant;
    }
}
