using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Host.Input;

/// <summary>
/// Official Windows SendInput API injector for remote mouse and keyboard control.
/// Respects Windows security boundaries (UIPI / Secure Desktop) without bypassing OS protections.
/// </summary>
public sealed class Win32InputInjector : IInputInjector
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseEventFMove = 0x0001;
    private const uint MouseEventFLeftDown = 0x0002;
    private const uint MouseEventFLeftUp = 0x0004;
    private const uint MouseEventFRightDown = 0x0008;
    private const uint MouseEventFRightUp = 0x0010;
    private const uint MouseEventFMiddleDown = 0x0020;
    private const uint MouseEventFMiddleUp = 0x0040;
    private const uint MouseEventFXDown = 0x0080;
    private const uint MouseEventFXUp = 0x0100;
    private const uint MouseEventFWheel = 0x0800;
    private const uint MouseEventFHWheel = 0x1000;
    private const uint MouseEventFVirtualDesk = 0x4000;
    private const uint MouseEventFAbsolute = 0x8000;

    private const uint XButton1Data = 0x0001;
    private const uint XButton2Data = 0x0002;

    private const uint KeyEventFExtendedKey = 0x0001;
    private const uint KeyEventFKeyUp = 0x0002;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private const uint MapVkVkToVsc = 0;

    private readonly ILogger<Win32InputInjector> _logger;
    private readonly object _sync = new();
    private readonly HashSet<(ushort Vk, bool Extended)> _heldKeys = new();
    private readonly HashSet<RemoteMouseButton> _heldMouseButtons = new();

    public Win32InputInjector(ILogger<Win32InputInjector> logger)
    {
        _logger = logger;
    }

    public void Inject(in RemoteInputEvent inputEvent, MonitorInfo? activeMonitor)
    {
        lock (_sync)
        {
            switch (inputEvent.EventType)
            {
                case RemoteInputEventType.MouseMove:
                    InjectMouseMove(inputEvent.NormalizedX, inputEvent.NormalizedY, activeMonitor);
                    break;

                case RemoteInputEventType.MouseDown:
                    InjectMouseButton(inputEvent.NormalizedX, inputEvent.NormalizedY, inputEvent.MouseButton, isDown: true, activeMonitor);
                    break;

                case RemoteInputEventType.MouseUp:
                    InjectMouseButton(inputEvent.NormalizedX, inputEvent.NormalizedY, inputEvent.MouseButton, isDown: false, activeMonitor);
                    break;

                case RemoteInputEventType.MouseWheel:
                    InjectMouseWheel(inputEvent.NormalizedX, inputEvent.NormalizedY, inputEvent.WheelDelta, horizontal: false, activeMonitor);
                    break;

                case RemoteInputEventType.MouseHWheel:
                    InjectMouseWheel(inputEvent.NormalizedX, inputEvent.NormalizedY, inputEvent.WheelDelta, horizontal: true, activeMonitor);
                    break;

                case RemoteInputEventType.KeyDown:
                    InjectKey(inputEvent.VirtualKey, inputEvent.ScanCode, inputEvent.IsExtendedKey, isKeyUp: false);
                    break;

                case RemoteInputEventType.KeyUp:
                    InjectKey(inputEvent.VirtualKey, inputEvent.ScanCode, inputEvent.IsExtendedKey, isKeyUp: true);
                    break;

                case RemoteInputEventType.ReleaseAll:
                    ReleaseAllHeldInputsLocked();
                    break;
            }
        }
    }

    public void ReleaseAllHeldInputs()
    {
        lock (_sync)
        {
            ReleaseAllHeldInputsLocked();
        }
    }

    private void InjectMouseMove(float normX, float normY, MonitorInfo? activeMonitor)
    {
        var (absX, absY) = CoordinateMapper.MapToVirtualDesktop(normX, normY, activeMonitor, GetVirtualDesktopBounds());
        var input = CreateMouseInput(absX, absY, 0, MouseEventFMove | MouseEventFAbsolute | MouseEventFVirtualDesk);
        DispatchInputs([input]);
    }

    private void InjectMouseButton(float normX, float normY, RemoteMouseButton button, bool isDown, MonitorInfo? activeMonitor)
    {
        var (absX, absY) = CoordinateMapper.MapToVirtualDesktop(normX, normY, activeMonitor, GetVirtualDesktopBounds());
        (uint flag, uint mouseData) = button switch
        {
            RemoteMouseButton.Left => (isDown ? MouseEventFLeftDown : MouseEventFLeftUp, 0u),
            RemoteMouseButton.Right => (isDown ? MouseEventFRightDown : MouseEventFRightUp, 0u),
            RemoteMouseButton.Middle => (isDown ? MouseEventFMiddleDown : MouseEventFMiddleUp, 0u),
            RemoteMouseButton.XButton1 => (isDown ? MouseEventFXDown : MouseEventFXUp, XButton1Data),
            RemoteMouseButton.XButton2 => (isDown ? MouseEventFXDown : MouseEventFXUp, XButton2Data),
            _ => (0u, 0u)
        };

        if (flag == 0)
        {
            return;
        }

        if (isDown)
        {
            _heldMouseButtons.Add(button);
        }
        else
        {
            _heldMouseButtons.Remove(button);
        }

        var input = CreateMouseInput(
            absX,
            absY,
            mouseData,
            MouseEventFMove | MouseEventFAbsolute | MouseEventFVirtualDesk | flag);

        DispatchInputs([input]);
    }

    private void InjectMouseWheel(float normX, float normY, int wheelDelta, bool horizontal, MonitorInfo? activeMonitor)
    {
        if (wheelDelta == 0)
        {
            return;
        }

        var (absX, absY) = CoordinateMapper.MapToVirtualDesktop(normX, normY, activeMonitor, GetVirtualDesktopBounds());
        uint wheelFlag = horizontal ? MouseEventFHWheel : MouseEventFWheel;

        var inputs = new[]
        {
            CreateMouseInput(absX, absY, 0, MouseEventFMove | MouseEventFAbsolute | MouseEventFVirtualDesk),
            CreateMouseInput(0, 0, unchecked((uint)wheelDelta), wheelFlag)
        };

        DispatchInputs(inputs);
    }

    private void InjectKey(ushort virtualKey, ushort scanCode, bool isExtended, bool isKeyUp)
    {
        if (virtualKey == 0 && scanCode == 0)
        {
            return;
        }

        ushort resolvedScan = scanCode != 0
            ? scanCode
            : (ushort)MapVirtualKey(virtualKey, MapVkVkToVsc);

        uint flags = 0;
        if (isExtended) flags |= KeyEventFExtendedKey;
        if (isKeyUp) flags |= KeyEventFKeyUp;

        var keyTuple = (virtualKey, isExtended);
        if (isKeyUp)
        {
            _heldKeys.Remove(keyTuple);
        }
        else
        {
            _heldKeys.Add(keyTuple);
        }

        var input = new InputRecord
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeybdInput
                {
                    Vk = virtualKey,
                    Scan = resolvedScan,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = IntPtr.Zero
                }
            }
        };

        DispatchInputs([input]);
    }

    private void ReleaseAllHeldInputsLocked()
    {
        var inputs = new List<InputRecord>(_heldKeys.Count + _heldMouseButtons.Count);

        foreach (var (vk, extended) in _heldKeys)
        {
            uint flags = KeyEventFKeyUp | (extended ? KeyEventFExtendedKey : 0u);
            inputs.Add(new InputRecord
            {
                Type = InputKeyboard,
                Union = new InputUnion
                {
                    Keyboard = new KeybdInput
                    {
                        Vk = vk,
                        Scan = (ushort)MapVirtualKey(vk, MapVkVkToVsc),
                        Flags = flags
                    }
                }
            });
        }

        foreach (var button in _heldMouseButtons)
        {
            (uint flag, uint mouseData) = button switch
            {
                RemoteMouseButton.Left => (MouseEventFLeftUp, 0u),
                RemoteMouseButton.Right => (MouseEventFRightUp, 0u),
                RemoteMouseButton.Middle => (MouseEventFMiddleUp, 0u),
                RemoteMouseButton.XButton1 => (MouseEventFXUp, XButton1Data),
                RemoteMouseButton.XButton2 => (MouseEventFXUp, XButton2Data),
                _ => (0u, 0u)
            };

            if (flag != 0)
            {
                inputs.Add(CreateMouseInput(0, 0, mouseData, flag));
            }
        }

        _heldKeys.Clear();
        _heldMouseButtons.Clear();

        if (inputs.Count > 0)
        {
            DispatchInputs(inputs.ToArray());
        }
    }

    private void DispatchInputs(InputRecord[] inputs)
    {
        if (inputs.Length == 0)
        {
            return;
        }

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<InputRecord>());
        if (sent == 0)
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 0)
            {
                _logger.LogDebug("SendInput returned 0 (Win32Error={Error}; may be blocked by UIPI/elevated window).", err);
            }
        }
    }

    private static InputRecord CreateMouseInput(int dx, int dy, uint mouseData, uint flags) => new()
    {
        Type = InputMouse,
        Union = new InputUnion
        {
            Mouse = new MouseInput
            {
                Dx = dx,
                Dy = dy,
                MouseData = mouseData,
                Flags = flags,
                Time = 0,
                ExtraInfo = IntPtr.Zero
            }
        }
    };

    private static VirtualDesktopBounds GetVirtualDesktopBounds() => new(
        GetSystemMetrics(SmXVirtualScreen),
        GetSystemMetrics(SmYVirtualScreen),
        Math.Max(1, GetSystemMetrics(SmCxVirtualScreen)),
        Math.Max(1, GetSystemMetrics(SmCyVirtualScreen)));

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] InputRecord[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [StructLayout(LayoutKind.Sequential)]
    public struct InputRecord
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeybdInput Keyboard;
        [FieldOffset(0)] public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HardwareInput
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }
}
