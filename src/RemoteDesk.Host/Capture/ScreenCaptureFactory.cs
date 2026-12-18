using Microsoft.Extensions.Logging;
using Windows.Graphics.Capture;

namespace RemoteDesk.Host.Capture;

public sealed class ScreenCaptureFactory : IScreenCaptureFactory
{
    private readonly ILoggerFactory _loggerFactory;

    public ScreenCaptureFactory(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
    }

    public IReadOnlyList<MonitorDescriptor> GetMonitors() => MonitorEnumerator.GetMonitors();

    public IScreenCaptureSession CreateCaptureSession(int monitorIndex, int targetFps)
    {
        var monitors = GetMonitors();
        if (monitors.Count == 0)
        {
            throw new InvalidOperationException("Tidak ada monitor aktif yang terdeteksi pada komputer Host.");
        }

        var selected = monitorIndex >= 0 && monitorIndex < monitors.Count
            ? monitors[monitorIndex]
            : monitors[0];

        if (GraphicsCaptureSession.IsSupported())
        {
            try
            {
                var wgc = new WindowsGraphicsCaptureSession(
                    selected,
                    targetFps,
                    _loggerFactory.CreateLogger<WindowsGraphicsCaptureSession>());
                return wgc;
            }
            catch (Exception ex)
            {
                _loggerFactory.CreateLogger<ScreenCaptureFactory>()
                    .LogWarning(ex, "Windows Graphics Capture initialization failed; falling back to GDI capture.");
            }
        }

        return new GdiFallbackCaptureSession(
            selected,
            targetFps,
            _loggerFactory.CreateLogger<GdiFallbackCaptureSession>());
    }
}
