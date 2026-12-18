using RemoteDesk.Core.Models;

namespace RemoteDesk.Core.Abstractions;

public interface IDeviceRepository
{
    Task<IReadOnlyList<DeviceInfo>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<DeviceInfo?> GetByIpAsync(string ipAddress, CancellationToken cancellationToken = default);
    Task UpsertAsync(DeviceInfo device, CancellationToken cancellationToken = default);
    Task SetStatusByIpAsync(string ipAddress, DeviceStatus status, int? latencyMs = null, DateTimeOffset? lastSeenUtc = null, CancellationToken cancellationToken = default);
    Task MarkAllOfflineAsync(CancellationToken cancellationToken = default);
    Task SetFavoriteAsync(string deviceId, bool isFavorite, CancellationToken cancellationToken = default);
    Task DeleteAsync(string deviceId, CancellationToken cancellationToken = default);
}
