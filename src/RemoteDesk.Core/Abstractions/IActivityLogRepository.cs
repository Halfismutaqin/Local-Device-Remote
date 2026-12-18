using RemoteDesk.Core.Models;

namespace RemoteDesk.Core.Abstractions;

public interface IActivityLogRepository
{
    Task AddAsync(ActivityLogEntry entry, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ActivityLogEntry>> GetRecentAsync(int limit = 200, ActivityCategory? category = null, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}
