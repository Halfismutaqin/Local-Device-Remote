namespace RemoteDesk.Core.Models;

public enum ActivityCategory
{
    System = 0,
    Security = 1,
    Session = 2,
    FileTransfer = 3,
    Clipboard = 4,
    Settings = 5
}

public enum ActivitySeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

public sealed class ActivityLogEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public ActivityCategory Category { get; set; } = ActivityCategory.System;
    public ActivitySeverity Severity { get; set; } = ActivitySeverity.Info;
    public string Actor { get; set; } = Environment.UserName;
    public string RemoteIpAddress { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
}
