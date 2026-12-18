namespace RemoteDesk.Core.Abstractions;

public sealed record HostApprovalRequest(
    string ViewerDeviceName,
    string ViewerUserName,
    string ViewerIpAddress,
    string SecurityProtocol,
    TimeSpan Timeout);

public sealed record HostApprovalDecision(
    bool Approved,
    string? Reason = null);

public interface IHostApprovalService
{
    Task<HostApprovalDecision> RequestApprovalAsync(HostApprovalRequest request, CancellationToken cancellationToken = default);
}
