using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Microsoft.ML.OnnxRuntime;
using WhisperDesk.Core;
using WhisperDesk.Vad;
using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.VadHost;

internal sealed class VadInitializationException(VadErrorCode code) : Exception
{
    internal VadErrorCode Code { get; } = code;
}

internal static class PrivateVadRuntime
{
    private const string ExtendedLocalPrefix = @"\\?\";
    // Rooted for the child lifetime: never unload beneath ORT's static function tables.
    private static readonly List<IDisposable> Guards = [];
    private static readonly List<nint> Modules = [];
    private static readonly DOrtLoggingFunction DiscardLog = (_, _, _, _, _, _) => { };
    private static nint _ort;
    private static bool _resolverCalled;
    private static bool _opened;
    private static readonly (string Name, long Bytes, string Hash)[] Pins =
    [
        ("vcruntime140.dll", 123472, "184146852727a9db4eea06178716bec3cdbb1015c911f6b0f915b184ad7775b2"),
        ("vcruntime140_1.dll", 47264, "e6bfb3662ab4b1969a73441dbe35c96d51441b6bff8cf1fe7430bd5b246ca605"),
        ("msvcp140.dll", 553552, "def46aa6a8f72f27bafac0c43334419486a4d1dcdb6c479a8ef7034b3e1fa4cb"),
        ("msvcp140_1.dll", 35488, "2dd670f874562fbdca5b022df1943d70a57ba91fde559280e3a1daebe4db2380"),
        ("onnxruntime_providers_shared.dll", 21816, "b9b7ab9e2a8b08ee7ae4a7ac1c8bfd44a741f17ad8d0f764953140a57de0b796"),
        ("onnxruntime.dll", 16462648, "7e39e2bdbba836d98071ef28620735ba36a47c554cf794585269aecc50fab0da")
    ];

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static IVadProbabilitySession OpenSession()
    {
        if (_opened) throw new VadInitializationException(VadErrorCode.RuntimeUnavailable);
        _opened = true;
        var executable = NormalizeLocalProcessPath(Environment.ProcessPath ?? throw new InvalidOperationException());
        var host = Path.GetDirectoryName(executable) ?? throw new InvalidOperationException();
        var root = Path.GetDirectoryName(host) ?? throw new InvalidOperationException();
        var runtime = Path.GetDirectoryName(root) ?? throw new InvalidOperationException();
        if (Path.GetFileName(host) != "host" || Path.GetFileName(root) != "Vad" || Path.GetFileName(runtime) != "Runtime") throw new InvalidOperationException();
        foreach (var directory in new[] { runtime, root, host, Path.Combine(root, "native"), Path.Combine(root, "model") }) HoldDirectory(directory);
        var model = Path.Combine(root, "model", "silero-v6.2.1.onnx");
        try { HoldFile(model, VadModelIdentity.ModelBytes, VadModelIdentity.Sha256); }
        catch { throw new VadInitializationException(VadErrorCode.ModelUnavailable); }
        var held = new Dictionary<string, SafeFileHandle>();
        foreach (var pin in Pins)
        {
            held[pin.Name] = HoldFile(Path.Combine(root, "native", pin.Name), pin.Bytes, pin.Hash);
            if (GetModuleHandleW(pin.Name) != 0) throw new InvalidOperationException();
        }
        foreach (var pin in Pins)
        {
            var path = Path.Combine(root, "native", pin.Name);
            var module = LoadLibraryExW(VadNativePath.ForIo(path), 0, 0x100 | 0x800);
            if (module == 0) throw new InvalidOperationException();
            Modules.Add(module);
            var loaded = new StringBuilder(32768);
            var loadedLength = GetModuleFileNameW(module, loaded, loaded.Capacity);
            var loadedPath = NormalizeLoadedModulePath(loaded.ToString(), loadedLength, loaded.Capacity);
            if (!string.Equals(path, loadedPath, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
            using var check = File.OpenHandle(VadNativePath.ForIo(path), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!GetFileInformationByHandle(check, out var actual) || !GetFileInformationByHandle(held[pin.Name], out var expected) || actual.Volume != expected.Volume || actual.IndexHigh != expected.IndexHigh || actual.IndexLow != expected.IndexLow) throw new InvalidOperationException();
            if (pin.Name == "onnxruntime.dll") _ort = module;
        }
        return InitializeOrt(model);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IVadProbabilitySession InitializeOrt(string model)
    {
        OrtEnv.DisableDllImportResolver = true;
        NativeLibrary.SetDllImportResolver(typeof(OrtEnv).Assembly, Resolve);
        var options = new EnvironmentCreationOptions { logId = "vad", logLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_FATAL, loggingFunction = DiscardLog };
        OrtEnv.CreateInstanceWithOptions(ref options).DisableTelemetryEvents();
        if (!_resolverCalled) throw new InvalidOperationException(); // Ready requires observed custom resolver interception.
        return SileroVadSession.Open(VadNativePath.ForIo(model));
    }
    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != "onnxruntime" || _ort == 0) throw new DllNotFoundException();
        _resolverCalled = true;
        return _ort;
    }

    private static void HoldDirectory(string path)
    {
        var ioPath = VadNativePath.ForIo(path);
        if ((File.GetAttributes(ioPath) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException();
        var handle = CreateFileW(ioPath, 0x80, 3, 0, 3, 0x02000000, 0);
        if (handle.IsInvalid) { handle.Dispose(); throw new InvalidOperationException(); }
        Guards.Add(handle); VerifyFinalPath(handle, path);
    }
    private static SafeFileHandle HoldFile(string path, long bytes, string hash)
    {
        var ioPath = VadNativePath.ForIo(path);
        if ((File.GetAttributes(ioPath) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException();
        var file = new FileStream(ioPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Guards.Add(file); VerifyFinalPath(file.SafeFileHandle, path);
        if (file.Length != bytes || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(hash))) throw new InvalidDataException();
        return file.SafeFileHandle;
    }
    private static void VerifyFinalPath(SafeFileHandle handle, string path)
    {
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity || !string.Equals(buffer.ToString(), VadNativePath.ForIo(path), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
    }
    internal static string NormalizeLocalProcessPath(string path)
    {
        if (string.IsNullOrEmpty(path)) throw new IOException("VAD native path rejected.");
        var canonical = path.StartsWith(ExtendedLocalPrefix, StringComparison.Ordinal)
            ? path[ExtendedLocalPrefix.Length..]
            : path;
        _ = VadNativePath.ForIo(canonical);
        return canonical;
    }
    internal static string NormalizeLoadedModulePath(string path, uint returnedLength, int bufferCapacity)
    {
        if (bufferCapacity <= 0 || returnedLength == 0 || returnedLength >= (uint)bufferCapacity || returnedLength != path.Length)
            throw new IOException("VAD native path rejected.");
        return NormalizeLocalProcessPath(path);
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct FileInfo
    { public uint Attributes; public long Creation, Access, Write; public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder buffer, uint size, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadLibraryExW(string path, nint reserved, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetModuleFileNameW(nint module, StringBuilder path, int length);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfo info);
}
