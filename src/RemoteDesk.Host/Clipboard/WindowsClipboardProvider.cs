using System.Runtime.InteropServices;
using RemoteDesk.Core.Abstractions;

namespace RemoteDesk.Host.Clipboard;

/// <summary>
/// Thread-safe Win32 UTF-16 text clipboard provider with lock-retry handling (works from background threads without WPF dispatcher).
/// </summary>
public sealed class WindowsClipboardProvider : IClipboardProvider
{
    private const uint CfUnicodeText = 13;
    private const uint CfHDrop = 15;
    private const uint GmemMoveable = 0x0002;

    public uint GetSequenceNumber() => GetClipboardSequenceNumber();

    public async Task<string?> GetTextAsync(CancellationToken cancellationToken = default)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Skip reading text when clipboard holds copied files (CF_HDROP)
            if (IsClipboardFormatAvailable(CfHDrop) || !IsClipboardFormatAvailable(CfUnicodeText))
            {
                return null;
            }

            if (!OpenClipboard(IntPtr.Zero))
            {
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                IntPtr handle = GetClipboardData(CfUnicodeText);
                if (handle == IntPtr.Zero)
                {
                    return null;
                }

                IntPtr ptr = GlobalLock(handle);
                if (ptr == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    return Marshal.PtrToStringUni(ptr);
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }

        return null;
    }

    public async Task SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        text ??= string.Empty;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!OpenClipboard(IntPtr.Zero))
            {
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
                continue;
            }

            IntPtr hGlobal = IntPtr.Zero;
            try
            {
                EmptyClipboard();

                int byteCount = (text.Length + 1) * sizeof(char);
                hGlobal = GlobalAlloc(GmemMoveable, (UIntPtr)byteCount);
                if (hGlobal == IntPtr.Zero)
                {
                    return;
                }

                IntPtr target = GlobalLock(hGlobal);
                if (target == IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                    return;
                }

                try
                {
                    Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
                    Marshal.WriteInt16(target, text.Length * sizeof(char), 0); // Null terminator
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }

                if (SetClipboardData(CfUnicodeText, hGlobal) == IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                }
                else
                {
                    // OS now owns hGlobal
                    hGlobal = IntPtr.Zero;
                }

                return;
            }
            finally
            {
                if (hGlobal != IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                }
                CloseClipboard();
            }
        }
    }

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetClipboardData(uint uFormat);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr hMem);
}
