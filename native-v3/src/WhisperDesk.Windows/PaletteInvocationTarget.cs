using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using WhisperDesk.Core;

namespace WhisperDesk.Windows;

/// <summary>Reads control identity only; native capture owns all text and safety checks.</summary>
public static class PaletteInvocationTarget
{
    public static ExpectedInsertionTarget? TryRead()
    {
        var top = GetForegroundWindow();
        if (top == 0) return null;
        var thread = GetWindowThreadProcessId(top, out var pid);
        if (thread == 0 || pid == 0 || pid == Environment.ProcessId) return null;
        var gui = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(thread, ref gui) || gui.Focus == 0 || gui.Active != top) return null;
        if (GetWindowThreadProcessId(gui.Focus, out var focusedPid) != thread || focusedPid != pid) return null;
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid || !GetProcessTimes(process, out var created, out _, out _, out _)) return null;
        var after = new GuiThreadInfo { Size = gui.Size };
        if (GetForegroundWindow() != top || !GetGUIThreadInfo(thread, ref after) || after.Focus != gui.Focus || after.Active != top ||
            GetWindowThreadProcessId(top, out var afterPid) != thread || afterPid != pid ||
            GetWindowThreadProcessId(gui.Focus, out var afterFocusPid) != thread || afterFocusPid != pid) return null;
        return created == 0 ? null : new(unchecked((ulong)top.ToInt64()), unchecked((ulong)gui.Focus.ToInt64()), pid, created, thread);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint process);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out ulong created, out ulong exited, out ulong kernel, out ulong user);
}
