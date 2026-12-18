using RemoteDesk.Core.Models;

namespace RemoteDesk.Core.Abstractions;

public sealed record DiscoveryStateChangedEventArgs(
    bool IsRunning,
    int ListeningPort,
    string StatusMessage);

public interface IDeviceDiscoveryService
{
    bool IsRunning { get; }
    string LocalNodeId { get; }
    string StatusMessage { get; }

    event EventHandler<DeviceInfo>? DeviceUpdated;
    event EventHandler? DevicesChanged;
    event EventHandler<DiscoveryStateChangedEventArgs>? StateChanged;

    Task TriggerScanAsync(CancellationToken cancellationToken = default);
    Task BroadcastAnnounceAsync(bool acceptingConnections, CancellationToken cancellationToken = default);
    Task BroadcastGoodbyeAsync(CancellationToken cancellationToken = default);
}
