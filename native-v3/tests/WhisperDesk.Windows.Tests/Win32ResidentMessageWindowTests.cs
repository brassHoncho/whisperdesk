using System.Runtime.InteropServices;
using WhisperDesk.Windows;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class Win32ResidentMessageWindowTests
{
    private const uint WmClose = 0x0010;

    [Fact]
    public void Creates_invisible_top_level_window_owned_by_the_calling_thread()
    {
        using var window = new Win32ResidentMessageWindow();
        var hwnd = window.Handle;

        Assert.NotEqual((nint)0, hwnd);
        Assert.True(IsWindow(hwnd));
        Assert.False(IsWindowVisible(hwnd));
        Assert.Equal((nint)0, GetParent(hwnd));
        Assert.Equal(GetCurrentThreadId(), GetWindowThreadProcessId(hwnd, out var processId));
        Assert.Equal((uint)Environment.ProcessId, processId);
    }

    [Fact]
    public void Dispose_destroys_once_and_clears_handle_and_notifies_once()
    {
        using var window = new Win32ResidentMessageWindow();
        var hwnd = window.Handle;
        var destroyedCount = 0;
        window.Destroyed += () => destroyedCount++;

        window.Dispose();

        Assert.Equal((nint)0, window.Handle);
        Assert.False(IsWindow(hwnd));
        Assert.Equal(1, destroyedCount);

        window.Dispose();

        Assert.Equal(1, destroyedCount);
    }

    [Fact]
    public void Unsolicited_close_destroys_window_and_dispose_remains_benign()
    {
        using var window = new Win32ResidentMessageWindow();
        var hwnd = window.Handle;
        var destroyedCount = 0;
        window.Destroyed += () => destroyedCount++;

        SendMessage(hwnd, WmClose, 0, 0);

        Assert.Equal((nint)0, window.Handle);
        Assert.False(IsWindow(hwnd));
        Assert.Equal(1, destroyedCount);
        window.Dispose();
        Assert.Equal(1, destroyedCount);
    }

    [DllImport("user32.dll", EntryPoint = "IsWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll", EntryPoint = "IsWindowVisible")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll", EntryPoint = "GetParent")]
    private static extern nint GetParent(nint hwnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);
}
