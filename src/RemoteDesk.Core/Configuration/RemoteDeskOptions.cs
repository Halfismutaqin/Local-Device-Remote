namespace RemoteDesk.Core.Configuration;

public sealed class RemoteDeskOptions
{
    public const string SectionName = "RemoteDesk";

    public int UdpDiscoveryPort { get; set; } = 49152;
    public int TcpControlPort { get; set; } = 49153;
    public int TcpFileTransferPort { get; set; } = 49154;

    public TimeSpan DiscoveryAnnounceInterval { get; set; } = TimeSpan.FromSeconds(4);
    public TimeSpan DiscoveryPeerTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan DiscoverySweepInterval { get; set; } = TimeSpan.FromSeconds(3);

    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan SessionHeartbeatInterval { get; set; } = TimeSpan.FromSeconds(4);
    public TimeSpan SessionHeartbeatTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public bool AllowLoopbackConnections { get; set; } = false;

    public string DeviceName { get; set; } = Environment.MachineName;
    public bool RequireHostApproval { get; set; } = true;
    public bool EnableUnattendedAccess { get; set; } = false;
    public string UnattendedPasswordHash { get; set; } = string.Empty;
    public TimeSpan HostApprovalTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public bool EnableClipboardSync { get; set; } = false;
    public bool StartHostOnLaunch { get; set; } = true;

    public string DataDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LDR");

    public string DatabasePath => Path.Combine(DataDirectory, "ldr.db");
    public string LogDirectory => Path.Combine(DataDirectory, "logs");
}
