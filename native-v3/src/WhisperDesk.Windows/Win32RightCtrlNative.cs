using System.Runtime.InteropServices;
using WhisperDesk.Core;

namespace WhisperDesk.Windows;

internal enum NativeTriState { Unknown, No, Yes }

internal readonly record struct NativeCall(bool Succeeded, int ErrorCode)
{
    internal static NativeCall Success() => new(true, 0);
    internal static NativeCall Failure(int errorCode) => new(false, errorCode);
}

internal readonly record struct NativeCall<T>(bool Succeeded, T Value, int ErrorCode)
{
    internal static NativeCall<T> Success(T value) => new(true, value, 0);
    internal static NativeCall<T> Failure(int errorCode) => new(false, default!, errorCode);
}

internal readonly record struct NativeKeyboardSample(bool Succeeded, KeyOccupancy Occupancy, int ErrorCode = 0);
internal readonly record struct RightCtrlNativeMessage(nint Hwnd, uint Message, nint WParam, nint LParam);
internal readonly record struct RightCtrlNativeKeyboardEvent(uint VirtualKey, uint ScanCode, uint Flags, uint Message = 0);
internal delegate nint RightCtrlWindowCallback(nint hwnd, uint message, nint wParam, nint lParam);
internal delegate nint RightCtrlKeyboardCallback(int code, nint wParam, nint lParam);

internal interface IRightCtrlNative
{
    NativeCall<nint> CreateHiddenWindow(RightCtrlWindowCallback callback);
    NativeCall RegisterSessionNotifications(nint hwnd);
    NativeCall<nint> GetOwnerDesktop();
    NativeTriState IsInputDesktop(nint desktop);
    NativeCall<nint> InstallKeyboardHook(RightCtrlKeyboardCallback callback);
    int GetMessage(out RightCtrlNativeMessage message);
    void DispatchMessage(RightCtrlNativeMessage message);
    nint DefWindowProcedure(nint hwnd, uint message, nint wParam, nint lParam);
    NativeCall PostControl(nint hwnd);
    void PostQuit();
    RightCtrlNativeKeyboardEvent ReadKeyboardEvent(nint pointer);
    nint CallNext(int code, nint wParam, nint lParam);
    NativeCall Unhook(nint handle);
    NativeCall UnregisterSessionNotifications(nint hwnd);
    NativeCall DestroyWindow(nint hwnd);
    NativeCall UnregisterWindowClass();
    short SampleKey(int virtualKey);
    NativeKeyboardSample SampleInitialKeyboard();
}

internal sealed class Win32RightCtrlNative : IRightCtrlNative
{
    private const int WhKeyboardLl = 13;
    private const uint WsOverlapped = 0;
    private const uint WsExNoActivate = 0x08000000;
    private const int NotifyForThisSession = 0;
    private const int UoiIo = 6;
    private readonly string _className = $"WhisperDesk.RightCtrl.{Environment.ProcessId}.{Guid.NewGuid():N}";
    private nint _module;
    private ushort _classAtom;
    private RightCtrlWindowCallback? _windowCallback;
    private RightCtrlKeyboardCallback? _keyboardCallback;

    public NativeCall<nint> CreateHiddenWindow(RightCtrlWindowCallback callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _module = GetModuleHandleW(null);
        if (_module == 0) return NativeCall<nint>.Failure(Marshal.GetLastPInvokeError());
        _windowCallback = callback;
        var windowClass = new WndClassEx
        {
            Size = (uint)Marshal.SizeOf<WndClassEx>(),
            WindowProcedure = callback,
            Instance = _module,
            ClassName = _className
        };
        _classAtom = RegisterClassExW(ref windowClass);
        if (_classAtom == 0) return NativeCall<nint>.Failure(Marshal.GetLastPInvokeError());
        var hwnd = CreateWindowExW(WsExNoActivate, _className, string.Empty, WsOverlapped,
            0, 0, 0, 0, 0, 0, _module, 0);
        return hwnd == 0
            ? NativeCall<nint>.Failure(Marshal.GetLastPInvokeError())
            : NativeCall<nint>.Success(hwnd);
    }

    public NativeCall RegisterSessionNotifications(nint hwnd) => WTSRegisterSessionNotification(hwnd, NotifyForThisSession)
        ? NativeCall.Success()
        : NativeCall.Failure(Marshal.GetLastPInvokeError());

    public NativeCall<nint> GetOwnerDesktop()
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        return desktop == 0
            ? NativeCall<nint>.Failure(Marshal.GetLastPInvokeError())
            : NativeCall<nint>.Success(desktop);
    }

    public NativeTriState IsInputDesktop(nint desktop)
    {
        if (desktop == 0) return NativeTriState.Unknown;
        if (!GetUserObjectInformationW(desktop, UoiIo, out var receivesInput, sizeof(int), out _))
        {
            _ = Marshal.GetLastPInvokeError();
            return NativeTriState.Unknown;
        }
        return receivesInput != 0 ? NativeTriState.Yes : NativeTriState.No;
    }

    public NativeCall<nint> InstallKeyboardHook(RightCtrlKeyboardCallback callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _keyboardCallback = callback;
        var hook = SetWindowsHookExW(WhKeyboardLl, callback, _module, 0);
        return hook == 0
            ? NativeCall<nint>.Failure(Marshal.GetLastPInvokeError())
            : NativeCall<nint>.Success(hook);
    }

    public int GetMessage(out RightCtrlNativeMessage message)
    {
        var result = GetMessageW(out var native, 0, 0, 0);
        if (result == -1) _ = Marshal.GetLastPInvokeError();
        message = new(native.Hwnd, native.Message, native.WParam, native.LParam);
        return result;
    }

    public void DispatchMessage(RightCtrlNativeMessage message)
    {
        var native = new NativeMessage
        {
            Hwnd = message.Hwnd,
            Message = message.Message,
            WParam = message.WParam,
            LParam = message.LParam
        };
        _ = DispatchMessageW(ref native);
    }

    public nint DefWindowProcedure(nint hwnd, uint message, nint wParam, nint lParam) =>
        DefWindowProcW(hwnd, message, wParam, lParam);

    public NativeCall PostControl(nint hwnd) => PostMessageW(hwnd, RightCtrlInputAdapter.WmControl, 0, 0)
        ? NativeCall.Success()
        : NativeCall.Failure(Marshal.GetLastPInvokeError());

    public void PostQuit() => PostQuitMessage(0);

    public RightCtrlNativeKeyboardEvent ReadKeyboardEvent(nint pointer)
    {
        var input = Marshal.PtrToStructure<KbdLlHookStruct>(pointer);
        return new(input.VirtualKey, input.ScanCode, input.Flags);
    }

    public nint CallNext(int code, nint wParam, nint lParam) => CallNextHookEx(0, code, wParam, lParam);

    public NativeCall Unhook(nint handle) => UnhookWindowsHookEx(handle)
        ? NativeCall.Success()
        : NativeCall.Failure(Marshal.GetLastPInvokeError());

    public NativeCall UnregisterSessionNotifications(nint hwnd) => WTSUnRegisterSessionNotification(hwnd)
        ? NativeCall.Success()
        : NativeCall.Failure(Marshal.GetLastPInvokeError());

    public NativeCall DestroyWindow(nint hwnd) => global::WhisperDesk.Windows.Win32RightCtrlNative.DestroyWindowNative(hwnd)
        ? NativeCall.Success()
        : NativeCall.Failure(Marshal.GetLastPInvokeError());

    public NativeCall UnregisterWindowClass()
    {
        if (_classAtom == 0) return NativeCall.Success();
        if (!UnregisterClassW(_className, _module)) return NativeCall.Failure(Marshal.GetLastPInvokeError());
        _classAtom = 0;
        _windowCallback = null;
        return NativeCall.Success();
    }

    public short SampleKey(int virtualKey) => GetAsyncKeyState(virtualKey);

    public NativeKeyboardSample SampleInitialKeyboard()
    {
        var down = new List<int>();
        for (var virtualKey = 1; virtualKey <= 254; virtualKey++)
        {
            if (virtualKey <= 6 || virtualKey is 0x10 or 0x11 or 0x12) continue;
            if ((GetAsyncKeyState(virtualKey) & unchecked((short)0x8000)) != 0) down.Add(virtualKey);
        }
        return new(true, new KeyOccupancy([.. down]));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        internal uint Size;
        internal uint Style;
        [MarshalAs(UnmanagedType.FunctionPtr)] internal RightCtrlWindowCallback WindowProcedure;
        internal int ClassExtra;
        internal int WindowExtra;
        internal nint Instance;
        internal nint Icon;
        internal nint Cursor;
        internal nint Background;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? MenuName;
        [MarshalAs(UnmanagedType.LPWStr)] internal string ClassName;
        internal nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        internal nint Hwnd;
        internal uint Message;
        internal nint WParam;
        internal nint LParam;
        internal uint Time;
        internal NativePoint Point;
        internal uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { internal int X; internal int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        internal uint VirtualKey;
        internal uint ScanCode;
        internal uint Flags;
        internal uint Time;
        internal nuint ExtraInfo;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? moduleName);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WndClassEx windowClass);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint extendedStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int hookId, RightCtrlKeyboardCallback callback, nint module, uint threadId);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetMessageW(out NativeMessage message, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref NativeMessage message);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll", EntryPoint = "DestroyWindow", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindowNative(nint hwnd);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string className, nint instance);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint GetThreadDesktop(uint threadId);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, out int information, int length, out uint needed);
    [DllImport("wtsapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(nint hwnd, int flags);
    [DllImport("wtsapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(nint hwnd);
}
