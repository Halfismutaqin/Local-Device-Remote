namespace RemoteDesk.Core.Models;

public sealed class LocalEndpointInfo
{
    public string DeviceId { get; init; } = string.Empty;
    public string MachineName { get; init; } = Environment.MachineName;
    public string UserName { get; init; } = Environment.UserName;
    public string PrimaryIpAddress { get; init; } = "127.0.0.1";
    public IReadOnlyList<string> AllLocalIpAddresses { get; init; } = Array.Empty<string>();
    public int ControlPort { get; init; } = 49153;
    public int DiscoveryPort { get; init; } = 49152;
    public HostServiceState HostState { get; init; } = HostServiceState.Stopped;
}

public sealed record ActiveSessionInfo(
    string SessionId,
    string RemoteDeviceName,
    string RemoteIpAddress,
    int RemotePort,
    SessionDirection Direction,
    DateTimeOffset ConnectedAtUtc,
    string RemoteUserName = "",
    int? LatencyMs = null,
    string StatusText = "Terhubung",
    string SecurityProtocol = "TLS 1.3",
    string AuthMethod = "Host Approval");

public sealed record ConnectionAttemptResult(
    bool Succeeded,
    string Message,
    ActiveSessionInfo? Session = null,
    bool RequiresCertificateTrustConfirmation = false,
    string? TargetIpAddress = null,
    string? ExpectedCertFingerprint = null,
    string? ObservedCertFingerprint = null);
