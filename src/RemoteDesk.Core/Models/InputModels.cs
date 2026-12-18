namespace RemoteDesk.Core.Models;

public enum RemoteInputEventType : byte
{
    MouseMove = 1,
    MouseDown = 2,
    MouseUp = 3,
    MouseWheel = 4,
    MouseHWheel = 5,
    KeyDown = 6,
    KeyUp = 7,
    ReleaseAll = 8
}

public enum RemoteMouseButton : byte
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 3,
    XButton1 = 4,
    XButton2 = 5
}

public readonly record struct RemoteInputEvent(
    RemoteInputEventType EventType,
    float NormalizedX = 0f,
    float NormalizedY = 0f,
    RemoteMouseButton MouseButton = RemoteMouseButton.None,
    int WheelDelta = 0,
    ushort VirtualKey = 0,
    ushort ScanCode = 0,
    bool IsExtendedKey = false);
