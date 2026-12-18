using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Host.FileTransfer;

/// <summary>
/// Resolves the active folder in Windows File Explorer (including Windows 11 tabs) or Desktop
/// using Win32 WindowFromPoint / GetForegroundWindow and Shell.Application COM interop.
/// </summary>
public sealed class WindowsActiveTargetDirectoryResolver : IActiveTargetDirectoryResolver
{
    private const uint GaRoot = 2;
    private const uint ShcneUpdateDir = 0x00001000;
    private const uint ShcneUpdateItem = 0x00002000;
    private const uint ShcnfPathW = 0x0005;

    private readonly ILogger<WindowsActiveTargetDirectoryResolver> _logger;

    public WindowsActiveTargetDirectoryResolver(ILogger<WindowsActiveTargetDirectoryResolver> logger)
    {
        _logger = logger;
    }

    public string ResolveTargetDirectory(MonitorInfo? activeMonitor, float? dropNormalizedX, float? dropNormalizedY)
    {
        var desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        try
        {
            IntPtr targetRootHwnd = ResolveTargetWindowHandle(activeMonitor, dropNormalizedX, dropNormalizedY);
            if (targetRootHwnd != IntPtr.Zero)
            {
                var className = GetWindowClassName(targetRootHwnd);

                // Desktop explicitly targeted
                if (IsDesktopClass(className))
                {
                    return desktopPath;
                }

                // File Explorer explicitly targeted (foreground or directly under drop coordinates)
                if (IsExplorerClass(className))
                {
                    var explorerPath = TryGetExplorerPathForWindow(targetRootHwnd);
                    if (!string.IsNullOrWhiteSpace(explorerPath) && Directory.Exists(explorerPath))
                    {
                        _logger.LogInformation("Resolved active File Explorer target directory: {Path}", explorerPath);
                        return explorerPath;
                    }
                }
            }

            // If user dropped onto Desktop / non-Explorer window or pasted while Desktop was visible,
            // check whether the foreground window is an Explorer window (for keyboard paste context).
            if (!dropNormalizedX.HasValue)
            {
                var fg = GetAncestor(GetForegroundWindow(), GaRoot);
                if (fg != IntPtr.Zero && IsExplorerClass(GetWindowClassName(fg)))
                {
                    var fgPath = TryGetExplorerPathForWindow(fg);
                    if (!string.IsNullOrWhiteSpace(fgPath) && Directory.Exists(fgPath))
                    {
                        return fgPath;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not inspect active File Explorer window; defaulting to Desktop.");
        }

        return desktopPath;
    }

    public void NotifyFilePlaced(string directoryPath, string fullFilePath)
    {
        try
        {
            SHChangeNotify(ShcneUpdateDir, ShcnfPathW, directoryPath, null);
            SHChangeNotify(ShcneUpdateItem, ShcnfPathW, fullFilePath, null);
        }
        catch
        {
            // Best effort UI refresh
        }
    }

    private static IntPtr ResolveTargetWindowHandle(MonitorInfo? activeMonitor, float? normX, float? normY)
    {
        if (normX.HasValue && normY.HasValue && activeMonitor is not null && activeMonitor.Width > 0 && activeMonitor.Height > 0)
        {
            int px = activeMonitor.Left + (int)Math.Round(Math.Clamp(normX.Value, 0f, 1f) * Math.Max(1, activeMonitor.Width - 1));
            int py = activeMonitor.Top + (int)Math.Round(Math.Clamp(normY.Value, 0f, 1f) * Math.Max(1, activeMonitor.Height - 1));

            var ptHwnd = WindowFromPoint(new NativePoint { X = px, Y = py });
            if (ptHwnd != IntPtr.Zero)
            {
                var root = GetAncestor(ptHwnd, GaRoot);
                return root != IntPtr.Zero ? root : ptHwnd;
            }
        }

        var fg = GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            var root = GetAncestor(fg, GaRoot);
            return root != IntPtr.Zero ? root : fg;
        }

        return IntPtr.Zero;
    }

    private string? TryGetExplorerPathForWindow(IntPtr targetHwnd)
    {
        string? resolved = null;

        // Shell.Application COM queries are most reliable on an STA thread
        var thread = new Thread(() =>
        {
            object? shellObj = null;
            object? windowsObj = null;
            try
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType is null)
                {
                    return;
                }

                shellObj = Activator.CreateInstance(shellType);
                if (shellObj is null)
                {
                    return;
                }

                dynamic shell = shellObj;
                windowsObj = shell.Windows();
                dynamic windows = windowsObj;
                int count = (int)windows.Count;

                for (int i = 0; i < count; i++)
                {
                    object? itemObj = null;
                    try
                    {
                        itemObj = windows.Item(i);
                        if (itemObj is null) continue;

                        dynamic item = itemObj;
                        long hwndVal = Convert.ToInt64(item.HWND);
                        if (new IntPtr(hwndVal) != targetHwnd)
                        {
                            continue;
                        }

                        // Try active folder path via Document.Folder.Self.Path first (supports Windows 11 active tab)
                        string? path = null;
                        try
                        {
                            dynamic doc = item.Document;
                            if (doc is not null)
                            {
                                dynamic folder = doc.Folder;
                                if (folder is not null)
                                {
                                    dynamic self = folder.Self;
                                    if (self is not null)
                                    {
                                        path = self.Path as string;
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // Fallback to LocationURL
                        }

                        if (string.IsNullOrWhiteSpace(path))
                        {
                            string? url = item.LocationURL as string;
                            if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile)
                            {
                                path = uri.LocalPath;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                        {
                            resolved = path;
                            return;
                        }
                    }
                    catch
                    {
                        // Ignore individual non-filesystem Shell windows (e.g. Control Panel, This PC)
                    }
                    finally
                    {
                        if (itemObj is not null && Marshal.IsComObject(itemObj))
                        {
                            Marshal.ReleaseComObject(itemObj);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Shell.Application enumeration failed.");
            }
            finally
            {
                if (windowsObj is not null && Marshal.IsComObject(windowsObj))
                {
                    Marshal.ReleaseComObject(windowsObj);
                }
                if (shellObj is not null && Marshal.IsComObject(shellObj))
                {
                    Marshal.ReleaseComObject(shellObj);
                }
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(2));

        return resolved;
    }

    private static string GetWindowClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : string.Empty;
    }

    private static bool IsDesktopClass(string className) =>
        string.Equals(className, "Progman", StringComparison.OrdinalIgnoreCase)
        || string.Equals(className, "WorkerW", StringComparison.OrdinalIgnoreCase);

    private static bool IsExplorerClass(string className) =>
        string.Equals(className, "CabinetWClass", StringComparison.OrdinalIgnoreCase)
        || string.Equals(className, "ExploreWClass", StringComparison.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint pt);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string? dwItem1, string? dwItem2);
}
