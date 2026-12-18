namespace RemoteDesk.Core.Models;

public sealed record LanScanHostResult(
    string IpAddress,
    string HostName,
    string MacAddress,
    int? LatencyMs,
    bool IsLdrPortOpen,
    int LdrPort,
    bool IsLocalMachine)
{
    public string StatusLabel => IsLocalMachine
        ? "Komputer Ini"
        : (IsLdrPortOpen ? "LDR Aktif" : "Online di LAN");

    public string LatencyDisplay => LatencyMs.HasValue ? $"{LatencyMs.Value} ms" : "ARP";
    public string DisplayHostName => string.IsNullOrWhiteSpace(HostName) ? "—" : HostName;
    public string DisplayMacAddress => string.IsNullOrWhiteSpace(MacAddress) ? "—" : MacAddress;
    public bool CanConnectRemote => !IsLocalMachine;
}

public sealed record LanScanProgress(
    int ScannedCount,
    int TotalCount,
    int FoundCount,
    LanScanHostResult? DiscoveredHost = null)
{
    public double ProgressPercent => TotalCount > 0 ? Math.Clamp(ScannedCount * 100.0 / TotalCount, 0, 100) : 0;
}
