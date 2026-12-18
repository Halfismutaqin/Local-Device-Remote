using System.Runtime.InteropServices;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Host.Capture;

public sealed record MonitorDescriptor(IntPtr Handle, MonitorInfo Info);

public static class MonitorEnumerator
{
    private const int MonitorInfoFlagPrimary = 1;

    public static IReadOnlyList<MonitorDescriptor> GetMonitors()
    {
        var list = new List<MonitorDescriptor>();
        int index = 0;

        EnumDisplayMonitors(
            IntPtr.Zero,
            IntPtr.Zero,
            (IntPtr hMonitor, IntPtr _, ref Rect _, IntPtr _) =>
            {
                var infoEx = new MonitorInfoEx { CbSize = Marshal.SizeOf<MonitorInfoEx>() };
                if (GetMonitorInfo(hMonitor, ref infoEx))
                {
                    int width = Math.Max(1, infoEx.RcMonitor.Right - infoEx.RcMonitor.Left);
                    int height = Math.Max(1, infoEx.RcMonitor.Bottom - infoEx.RcMonitor.Top);
                    bool isPrimary = (infoEx.DwFlags & MonitorInfoFlagPrimary) != 0;
                    string deviceName = string.IsNullOrWhiteSpace(infoEx.SzDevice) ? $"DISPLAY{index + 1}" : infoEx.SzDevice;
                    string friendly = isPrimary
                        ? $"Monitor {index + 1} (Utama — {width}×{height})"
                        : $"Monitor {index + 1} ({width}×{height})";

                    list.Add(new MonitorDescriptor(
                        hMonitor,
                        new MonitorInfo(
                            index,
                            deviceName,
                            friendly,
                            infoEx.RcMonitor.Left,
                            infoEx.RcMonitor.Top,
                            width,
                            height,
                            isPrimary)));
                    index++;
                }

                return true;
            },
            IntPtr.Zero);

        // Sort primary first and re-index cleanly
        var ordered = list
            .OrderByDescending(m => m.Info.IsPrimary)
            .ThenBy(m => m.Info.Left)
            .ThenBy(m => m.Info.Top)
            .Select((m, idx) => new MonitorDescriptor(
                m.Handle,
                m.Info with
                {
                    Index = idx,
                    FriendlyName = m.Info.IsPrimary
                        ? $"Monitor {idx + 1} (Utama — {m.Info.Width}×{m.Info.Height})"
                        : $"Monitor {idx + 1} ({m.Info.Width}×{m.Info.Height})"
                }))
            .ToList();

        return ordered;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int CbSize;
        public Rect RcMonitor;
        public Rect RcWork;
        public int DwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string SzDevice;
    }
}
