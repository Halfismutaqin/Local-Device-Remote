using RemoteDesk.Core.Models;

namespace RemoteDesk.Core.Abstractions;

public interface IHostService
{
    HostServiceState State { get; }
    string StatusMessage { get; }
    int ListeningPort { get; }
    int ActiveIncomingSessions { get; }
    IReadOnlyList<ActiveSessionInfo> IncomingSessions { get; }
    event EventHandler<HostServiceState>? StateChanged;
    event EventHandler? IncomingSessionsChanged;

    Task StartHostAsync(CancellationToken cancellationToken = default);
    Task PauseHostAsync(CancellationToken cancellationToken = default);
    Task ResumeHostAsync(CancellationToken cancellationToken = default);
    Task DisconnectIncomingSessionAsync(string sessionId, CancellationToken cancellationToken = default);
    Task DisconnectAllIncomingAsync(CancellationToken cancellationToken = default);
}
