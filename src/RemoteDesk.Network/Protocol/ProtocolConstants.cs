namespace RemoteDesk.Network.Protocol;

public static class ProtocolConstants
{
    public const string ApplicationProtocol = "REMOTEDESK-LAN";
    public const int ProtocolVersion = 1;

    public const int DefaultUdpDiscoveryPort = 49152;
    public const int DefaultTcpControlPort = 49153;
    public const int DefaultTcpFileTransferPort = 49154;

    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(5);
}
