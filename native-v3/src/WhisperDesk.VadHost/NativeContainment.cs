using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace WhisperDesk.VadHost;

internal static class NativeContainment
{
    private static SafeFileHandle? _null;
    private static nint _ucrt;
    internal static void Initialize()
    {
        if (!SetDefaultDllDirectories(0x800)) throw new InvalidOperationException(); // System32 only.
        _null = CreateFileW("NUL", 0x40000000, 3, 0, 3, 0, 0);
        if (_null.IsInvalid || !SetStdHandle(-11, _null.DangerousGetHandle()) || !SetStdHandle(-12, _null.DangerousGetHandle())) throw new InvalidOperationException();
        _ucrt = LoadLibraryExW(Path.Combine(Environment.SystemDirectory, "ucrtbase.dll"), 0, 0x800);
        if (_ucrt == 0) throw new InvalidOperationException();
        var stream = Marshal.GetDelegateForFunctionPointer<Iob>(GetProcAddress(_ucrt, "__acrt_iob_func"));
        var reopen = Marshal.GetDelegateForFunctionPointer<Reopen>(GetProcAddress(_ucrt, "freopen_s"));
        if (reopen(out _, "NUL", "w", stream(1)) != 0 || reopen(out _, "NUL", "w", stream(2)) != 0) throw new InvalidOperationException();
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint Iob(uint index);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Reopen(out nint result, [MarshalAs(UnmanagedType.LPStr)] string name, [MarshalAs(UnmanagedType.LPStr)] string mode, nint stream);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetDefaultDllDirectories(uint flags);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetStdHandle(int which, nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadLibraryExW(string path, nint reserved, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)] private static extern nint GetProcAddress(nint module, string name);
}
