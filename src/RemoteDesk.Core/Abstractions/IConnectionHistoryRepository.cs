using RemoteDesk.Core.Models;

namespace RemoteDesk.Core.Abstractions;

public interface IConnectionHistoryRepository
{
    Task<IReadOnlyList<ConnectionRecord>> GetRecentAsync(int limit = 100, CancellationToken cancellationToken = default);
    Task AddAsync(ConnectionRecord record, CancellationToken cancellationToken = default);
    Task UpdateEndAsync(string recordId, DateTimeOffset endedAtUtc, SessionEndStatus status, string? notes = null, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}
