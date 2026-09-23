using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WhisperDesk.Windows;

public sealed class Win32HotkeyNative : IHotkeyNative
{
    private NativeSubclassProcedure? _nativeCallback;
    private HotkeySubclassCallback? _managedCallback;

    public bool InstallSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId)
    {
        _managedCallback = callback;
        _nativeCallback = Forward;
        if (SetWindowSubclass(hwnd, _nativeCallback, subclassId, 0)) return true;
        _nativeCallback = null;
        _managedCallback = null;
        return false;
    }

    public bool RemoveSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId)
    {
        if (_nativeCallback is null || !ReferenceEquals(callback, _managedCallback)) return false;
        if (!RemoveWindowSubclass(hwnd, _nativeCallback, subclassId)) return false;
        _nativeCallback = null;
        _managedCallback = null;
        return true;
    }

    public bool RegisterHotKey(nint hwnd, int id, uint modifiers, int virtualKey) =>
        NativeRegisterHotKey(hwnd, id, modifiers, (uint)virtualKey);

    public bool UnregisterHotKey(nint hwnd, int id) => NativeUnregisterHotKey(hwnd, id);
    public nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam) => NativeDefSubclassProc(hwnd, message, wParam, lParam);
    public uint GetMessageTime() => unchecked((uint)NativeGetMessageTime());
    public uint GetTickCount() => NativeGetTickCount();
    public short GetAsyncKeyState(int virtualKey) => NativeGetAsyncKeyState(virtualKey);

    public static long MonotonicMilliseconds() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

    private nint Forward(nint hwnd, uint message, nint wParam, nint lParam, nuint subclassId, nuint referenceData) =>
        _managedCallback?.Invoke(hwnd, message, wParam, lParam) ?? NativeDefSubclassProc(hwnd, message, wParam, lParam);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint NativeSubclassProcedure(nint hwnd, uint message, nint wParam, nint lParam, nuint subclassId, nuint referenceData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hwnd, NativeSubclassProcedure callback, nuint subclassId, nuint referenceData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hwnd, NativeSubclassProcedure callback, nuint subclassId);

    [DllImport("comctl32.dll", EntryPoint = "DefSubclassProc")]
    private static extern nint NativeDefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "RegisterHotKey", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool NativeRegisterHotKey(nint hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", EntryPoint = "UnregisterHotKey", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool NativeUnregisterHotKey(nint hwnd, int id);

    [DllImport("user32.dll", EntryPoint = "GetMessageTime")]
    private static extern int NativeGetMessageTime();

    [DllImport("kernel32.dll", EntryPoint = "GetTickCount")]
    private static extern uint NativeGetTickCount();

    [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
    private static extern short NativeGetAsyncKeyState(int virtualKey);
}
