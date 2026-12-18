using RemoteDesk.Core.Models;

namespace RemoteDesk.Host.FileTransfer;

public interface IActiveTargetDirectoryResolver
{
    /// <summary>
    /// Resolves the active target directory on the Host machine based on either the drop point (Drag &amp; Drop)
    /// or the currently focused window (Ctrl+V Paste): active File Explorer folder, or Desktop as fallback.
    /// </summary>
    string ResolveTargetDirectory(MonitorInfo? activeMonitor, float? dropNormalizedX, float? dropNormalizedY);

    /// <summary>
    /// Notifies Windows Shell (Desktop / File Explorer) so the newly placed or replaced file refreshes immediately.
    /// </summary>
    void NotifyFilePlaced(string directoryPath, string fullFilePath);
}
