using RemoteDesk.Core.Models;

namespace RemoteDesk.Core.Abstractions;

public interface ILanSubnetScanner
{
    (string StartIp, string EndIp) GetDefaultRangeForAdapter(string localIp, string subnetMask);

    Task<IReadOnlyList<LanScanHostResult>> ScanRangeAsync(
        string startIp,
        string endIp,
        int ldrTcpPort,
        IProgress<LanScanProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
