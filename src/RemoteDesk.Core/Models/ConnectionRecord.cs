namespace RemoteDesk.Core.Models;

public sealed class ConnectionRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RemoteDeviceName { get; set; } = string.Empty;
    public string RemoteIpAddress { get; set; } = string.Empty;
    public string LocalUser { get; set; } = Environment.UserName;
    public SessionDirection Direction { get; set; } = SessionDirection.OutgoingViewer;
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAtUtc { get; set; }
    public SessionEndStatus Status { get; set; } = SessionEndStatus.Completed;
    public string Notes { get; set; } = string.Empty;

    public TimeSpan Duration =>
        EndedAtUtc.HasValue && EndedAtUtc.Value >= StartedAtUtc
            ? EndedAtUtc.Value - StartedAtUtc
            : TimeSpan.Zero;
}
