using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WhisperDesk.Windows;

public interface IResidentMessageWindow : IDisposable
{
    nint Handle { get; }
    event Action? Destroyed;
}

/// <summary>
/// An invisible top-level window on the caller's existing message-pump thread.
/// It is independent of Settings and can later receive shell restart broadcasts.
/// </summary>
public sealed class Win32ResidentMessageWindow : IResidentMessageWindow
{
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExNoActivate = 0x08000000;
    private const uint WmNcDestroy = 0x0082;
    private const nuint LifetimeSubclassId = 0x57444C46;
    private static readonly object RootGate = new();
    private static readonly Dictionary<nint, Win32ResidentMessageWindow> NativeRoots = [];
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private readonly Win32HotkeyNative _lifetimeNative = new();
    private readonly HotkeySubclassCallback _lifetimeCallback;
    public nint Handle { get; private set; }
    public event Action? Destroyed;

    public Win32ResidentMessageWindow()
    {
        _lifetimeCallback = ObserveLifetime;
        // STATIC is a predefined system class; no registered class needs retirement.
        // A separate lifetime observer survives shortcut-subclass removal and tracks
        // destruction even before shortcut initialization. Never probe a stale HWND.
        // No WS_VISIBLE, parent, owner, activation, or additional message-loop thread.
        Handle = CreateWindowEx(WsExToolWindow | WsExNoActivate, "STATIC",
            "WhisperDesk resident input", 0, 0, 0, 0, 0, 0, 0, 0, 0);
        if (Handle == 0) throw new Win32Exception(Marshal.GetLastWin32Error(),
            "The resident input window could not be created.");
        lock (RootGate) NativeRoots.Add(Handle, this);
        if (!_lifetimeNative.InstallSubclass(Handle, _lifetimeCallback, LifetimeSubclassId))
        {
            var installError = Marshal.GetLastWin32Error();
            var hwnd = Handle;
            if (!DestroyWindow(hwnd))
                // Keep the failed construction rooted as native cleanup ownership.
                // Nothing is registered and no replacement host is created.
                throw new Win32Exception(Marshal.GetLastWin32Error(),
                    $"The resident lifetime handler failed ({installError}) and its window still needs cleanup.");
            Handle = 0;
            lock (RootGate) NativeRoots.Remove(hwnd);
            throw new Win32Exception(installError, "The resident lifetime handler could not be installed.");
        }
    }

    public void Dispose()
    {
        if (Handle == 0) return;
        if (Environment.CurrentManagedThreadId != _ownerThread)
            throw new InvalidOperationException("The resident window must close on its owning thread.");
        if (!DestroyWindow(Handle)) throw new Win32Exception(Marshal.GetLastWin32Error(),
            "The resident input window could not be destroyed.");
        // WM_NCDESTROY clears ownership synchronously. Keep it on any failure.
        if (Handle != 0) throw new InvalidOperationException("Resident window destruction was not confirmed.");
    }

    private nint ObserveLifetime(nint hwnd, uint message, nint wParam, nint lParam)
    {
        // Always forward, and never let an exception escape a native callback.
        try { return _lifetimeNative.DefSubclassProc(hwnd, message, wParam, lParam); }
        catch { return 0; }
        finally
        {
            if (message == WmNcDestroy && Handle == hwnd)
            {
                Handle = 0;
                try { Destroyed?.Invoke(); }
                catch { /* Input is unavailable even if an observer cannot report it. */ }
                lock (RootGate) NativeRoots.Remove(hwnd);
            }
            GC.KeepAlive(_lifetimeCallback);
        }
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, string className, string name,
        uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hwnd);
}
