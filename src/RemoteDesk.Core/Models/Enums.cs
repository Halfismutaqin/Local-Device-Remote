namespace RemoteDesk.Core.Models;

public enum DeviceStatus
{
    Offline = 0,
    Online = 1,
    Connecting = 2,
    Connected = 3
}

public enum SessionDirection
{
    OutgoingViewer = 0,
    IncomingHost = 1
}

public enum SessionEndStatus
{
    Active = 0,
    Completed = 1,
    Rejected = 2,
    Failed = 3,
    Disconnected = 4
}

public enum HostServiceState
{
    Stopped = 0,
    Starting = 1,
    Ready = 2,
    Paused = 3,
    Error = 4
}

public enum NavigationSection
{
    Dashboard = 0,
    Devices = 1,
    RemoteSessions = 2,
    FileTransfer = 3,
    ConnectionHistory = 4,
    Settings = 5
}
