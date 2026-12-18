namespace RemoteDesk.Core.Models;

public enum FileTransferDirection
{
    Upload = 0,
    Download = 1
}

public enum FileTransferState
{
    WaitingApproval = 0,
    InProgress = 1,
    Completed = 2,
    Rejected = 3,
    Canceled = 4,
    Failed = 5
}

public sealed record RemoteFileEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    long SizeBytes,
    DateTimeOffset LastModifiedUtc);

public sealed record RemoteDirectoryListing(
    string CurrentPath,
    string? ParentPath,
    IReadOnlyList<RemoteFileEntry> Entries,
    string? ErrorMessage = null);

public sealed record FileTransferProgressInfo(
    string TransferId,
    string SessionId,
    string FileName,
    FileTransferDirection Direction,
    long BytesTransferred,
    long TotalBytes,
    double SpeedBytesPerSecond,
    FileTransferState State,
    string StatusMessage)
{
    public double ProgressPercent =>
        TotalBytes > 0 ? Math.Clamp(BytesTransferred * 100.0 / TotalBytes, 0.0, 100.0) : (State == FileTransferState.Completed ? 100.0 : 0.0);
}

public sealed record FileUploadOptions(
    string? ExplicitRemoteDirectory = null,
    bool UseActiveContextDirectory = false,
    bool OverwriteExisting = false,
    float? DropNormalizedX = null,
    float? DropNormalizedY = null);

public sealed record FileTransferResult(
    bool Succeeded,
    string TransferId,
    string Message,
    string? LocalPath = null,
    string? ResolvedRemoteDirectory = null);
