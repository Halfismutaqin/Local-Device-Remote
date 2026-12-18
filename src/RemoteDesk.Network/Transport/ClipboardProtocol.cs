namespace RemoteDesk.Network.Transport;

public enum ClipboardMessageType
{
    PermissionStatus = 1,
    ViewerOptInChanged = 2,
    TextUpdate = 3
}

public sealed class ClipboardSyncPayload
{
    public const int MaxTextLengthChars = 512_000; // ~1 MB UTF-16 cap for safety

    public ClipboardMessageType Type { get; set; }
    public bool SyncAllowedByHost { get; set; }
    public bool ViewerOptIn { get; set; }
    public string? Text { get; set; }
    public string? StatusMessage { get; set; }
}
