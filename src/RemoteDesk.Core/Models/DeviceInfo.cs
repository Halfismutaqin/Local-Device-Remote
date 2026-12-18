namespace RemoteDesk.Core.Models;

public sealed class DeviceInfo
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string DeviceName { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public int Port { get; set; } = 49153;
    public string OsVersion { get; set; } = "Windows";
    public DeviceStatus Status { get; set; } = DeviceStatus.Offline;
    public bool IsFavorite { get; set; }
    public bool IsManuallyAdded { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; } = DateTimeOffset.UtcNow;
    public int? LatencyMs { get; set; }
    public string CertFingerprint { get; set; } = string.Empty;
}
