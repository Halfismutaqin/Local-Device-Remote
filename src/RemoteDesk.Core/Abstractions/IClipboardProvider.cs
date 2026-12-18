namespace RemoteDesk.Core.Abstractions;

public interface IClipboardProvider
{
    uint GetSequenceNumber();
    Task<string?> GetTextAsync(CancellationToken cancellationToken = default);
    Task SetTextAsync(string text, CancellationToken cancellationToken = default);
}
