using RemoteDesk.Core.Models;

namespace RemoteDesk.Host.Input;

public interface IInputInjector
{
    void Inject(in RemoteInputEvent inputEvent, MonitorInfo? activeMonitor);
    void ReleaseAllHeldInputs();
}
