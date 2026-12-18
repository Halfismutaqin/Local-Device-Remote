using RemoteDesk.Core.Models;

namespace RemoteDesk.Core.Abstractions;

public sealed record FileTransferApprovalRequest(
    string TransferId,
    FileTransferDirection Direction,
    string FileName,
    long FileSizeBytes,
    string RemoteDeviceName,
    string RemoteUserName,
    string RemoteIpAddress,
    TimeSpan Timeout,
    string? TargetDirectory = null,
    bool WillOverwriteExisting = false);

public sealed record FileTransferApprovalDecision(
    bool Approved,
    string? Reason = null,
    string? SaveDirectoryOverride = null);

public interface IFileTransferApprovalService
{
    Task<FileTransferApprovalDecision> RequestApprovalAsync(
        FileTransferApprovalRequest request,
        CancellationToken cancellationToken = default);
}
