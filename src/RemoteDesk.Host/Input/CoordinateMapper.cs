using RemoteDesk.Core.Models;

namespace RemoteDesk.Host.Input;

public readonly record struct VirtualDesktopBounds(int Left, int Top, int Width, int Height);

public static class CoordinateMapper
{
    /// <summary>
    /// Maps normalized monitor coordinates [0..1] to Win32 SendInput virtual-desktop coordinates [0..65535].
    /// Supports multi-monitor setups including monitors positioned at negative coordinates.
    /// </summary>
    public static (int AbsX, int AbsY) MapToVirtualDesktop(
        float normalizedX,
        float normalizedY,
        MonitorInfo? activeMonitor,
        VirtualDesktopBounds virtualDesktop)
    {
        float clampedX = Math.Clamp(normalizedX, 0f, 1f);
        float clampedY = Math.Clamp(normalizedY, 0f, 1f);

        int vWidth = Math.Max(1, virtualDesktop.Width);
        int vHeight = Math.Max(1, virtualDesktop.Height);

        double targetPixelX;
        double targetPixelY;

        if (activeMonitor is not null && activeMonitor.Width > 0 && activeMonitor.Height > 0)
        {
            targetPixelX = activeMonitor.Left + clampedX * Math.Max(1, activeMonitor.Width - 1);
            targetPixelY = activeMonitor.Top + clampedY * Math.Max(1, activeMonitor.Height - 1);
        }
        else
        {
            targetPixelX = virtualDesktop.Left + clampedX * Math.Max(1, vWidth - 1);
            targetPixelY = virtualDesktop.Top + clampedY * Math.Max(1, vHeight - 1);
        }

        double normVirtualX = (targetPixelX - virtualDesktop.Left) / Math.Max(1, vWidth - 1);
        double normVirtualY = (targetPixelY - virtualDesktop.Top) / Math.Max(1, vHeight - 1);

        int absX = (int)Math.Round(Math.Clamp(normVirtualX, 0.0, 1.0) * 65535.0);
        int absY = (int)Math.Round(Math.Clamp(normVirtualY, 0.0, 1.0) * 65535.0);
        return (absX, absY);
    }
}
