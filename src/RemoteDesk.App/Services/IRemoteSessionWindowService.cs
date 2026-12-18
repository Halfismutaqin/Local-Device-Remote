using RemoteDesk.Core.Models;

namespace RemoteDesk.App.Services;

public interface IRemoteSessionWindowService
{
    void OpenOrActivateSessionWindow(ActiveSessionInfo session);
}
