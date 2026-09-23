using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using WhisperDesk.VadHost;

internal static class VadNativeLoaderDiagnostic
{
    private const int MaximumFrameBytes = 4096;
    private const uint LoadFlags = 0x100 | 0x800;
    private const string ExtendedPrefix = @"\\?\";
    private static readonly List<IDisposable> Guards = [];
    private static readonly List<nint> Modules = [];
    private static readonly (string Name, long Bytes, string Hash)[] Pins =
    [
        ("vcruntime140.dll", 123472, "184146852727a9db4eea06178716bec3cdbb1015c911f6b0f915b184ad7775b2"),
        ("vcruntime140_1.dll", 47264, "e6bfb3662ab4b1969a73441dbe35c96d51441b6bff8cf1fe7430bd5b246ca605"),
        ("msvcp140.dll", 553552, "def46aa6a8f72f27bafac0c43334419486a4d1dcdb6c479a8ef7034b3e1fa4cb"),
        ("msvcp140_1.dll", 35488, "2dd670f874562fbdca5b022df1943d70a57ba91fde559280e3a1daebe4db2380"),
        ("onnxruntime_providers_shared.dll", 21816, "b9b7ab9e2a8b08ee7ae4a7ac1c8bfd44a741f17ad8d0f764953140a57de0b796"),
        ("onnxruntime.dll", 16462648, "7e39e2bdbba836d98071ef28620735ba36a47c554cf794585269aecc50fab0da")
    ];

    internal static Task<int> RunAsync(string[] args, string mode)
    {
        var expectedCommand = "diagnose-loader-" + mode;
        if (mode is not ("canonical" or "extended")) return Task.FromResult(1);
        return VadInitializationDiagnostic.RunAuthenticatedAsync(args, expectedCommand, () => Execute(mode));
    }

    internal static int RunSchemaCheck()
    {
        try
        {
            CheckSchema();
            Console.WriteLine("LOADER_SCHEMA_CHECK_OK");
            return 0;
        }
        catch
        {
            Console.Error.WriteLine("LOADER_SCHEMA_CHECK_FAILED");
            return 2;
        }
    }

    private static (byte[] Body, int ExitCode) Execute(string mode)
    {
        try
        {
            NativeContainment.Initialize();
        }
        catch
        {
            return Report(new(1, mode, "setup-failed", null, null, 0));
        }

        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException();
        var executable = Path.GetFullPath(processPath);
        var host = Path.GetDirectoryName(executable) ?? throw new InvalidOperationException();
        var root = Path.GetDirectoryName(host) ?? throw new InvalidOperationException();
        var runtime = Path.GetDirectoryName(root) ?? throw new InvalidOperationException();
        var native = Path.GetFullPath(root + Path.DirectorySeparatorChar + "native");
        if (Path.GetFileName(executable) != "WhisperDesk.VadHost.TestHelper.exe" ||
            Path.GetFileName(host) != "host" || Path.GetFileName(root) != "Vad" ||
            Path.GetFileName(runtime) != "Runtime" || !Path.IsPathFullyQualified(executable) ||
            executable.StartsWith(@"\\", StringComparison.Ordinal)) throw new InvalidOperationException();

        foreach (var directory in new[] { runtime, root, host, native }) HoldDirectory(directory);
        var held = new Dictionary<string, SafeFileHandle>(StringComparer.Ordinal);
        foreach (var pin in Pins)
        {
            try
            {
                held.Add(pin.Name, HoldFile(native, pin.Name, pin.Bytes, pin.Hash));
            }
            catch
            {
                return Report(new(1, mode, "identity-failed", pin.Name, null, 0));
            }
        }

        foreach (var pin in Pins)
        {
            if (GetModuleHandleW(pin.Name) != 0)
                return Report(new(1, mode, "preloaded", pin.Name, null, 0));
        }

        var loadedCount = 0;
        foreach (var pin in Pins)
        {
            var canonicalPath = Path.GetFullPath(native + Path.DirectorySeparatorChar + pin.Name);
            var loadPath = mode == "extended" ? ExtendedPrefix + canonicalPath : canonicalPath;
            var module = LoadLibraryExW(loadPath, 0, LoadFlags);
            var nativeError = Marshal.GetLastPInvokeError();
            if (module == 0)
                return Report(new(1, mode, "load-failed", pin.Name, nativeError, loadedCount));
            Modules.Add(module);

            try
            {
                VerifyLoadedIdentity(module, canonicalPath, ExtendedPrefix + canonicalPath, held[pin.Name]);
            }
            catch
            {
                return Report(new(1, mode, "identity-failed", pin.Name, null, loadedCount));
            }
            loadedCount++;
        }

        return Report(new(1, mode, "loaded", null, null, loadedCount));
    }

    private static (byte[] Body, int ExitCode) Report(LoaderEnvelope envelope)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(envelope);
        if (!ValidateEnvelope(body, envelope.Mode) || body.Length is <= 0 or > MaximumFrameBytes)
            throw new InvalidOperationException();
        return (body, envelope.Phase == "loaded" ? 0 : 2);
    }

    private static void HoldDirectory(string canonicalPath)
    {
        var extendedPath = ExtendedPrefix + canonicalPath;
        if ((File.GetAttributes(extendedPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException();
        var handle = CreateFileW(extendedPath, 0x80, 1, 0, 3, 0x02000000, 0);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new InvalidOperationException();
        }
        Guards.Add(handle);
        VerifyFinalPath(handle, canonicalPath);
    }

    private static SafeFileHandle HoldFile(string nativeDirectory, string name, long bytes, string hash)
    {
        var canonicalPath = Path.GetFullPath(nativeDirectory + Path.DirectorySeparatorChar + name);
        var extendedPath = ExtendedPrefix + canonicalPath;
        if ((File.GetAttributes(extendedPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException();
        var file = new FileStream(extendedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Guards.Add(file);
        VerifyFinalPath(file.SafeFileHandle, canonicalPath);
        if (file.Length != bytes ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(hash)))
            throw new InvalidDataException();
        return file.SafeFileHandle;
    }

    private static void VerifyLoadedIdentity(nint module, string canonicalPath,
        string extendedPath, SafeFileHandle held)
    {
        var loadedPath = new StringBuilder(32768);
        var length = GetModuleFileNameW(module, loadedPath, loadedPath.Capacity);
        if (length == 0 || length >= loadedPath.Capacity ||
            !string.Equals(NormalizeLocalPath(loadedPath.ToString()), canonicalPath,
                StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();

        using var check = File.OpenHandle(extendedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!GetFileInformationByHandle(check, out var actual) ||
            !GetFileInformationByHandle(held, out var expected) || actual.Volume != expected.Volume ||
            actual.IndexHigh != expected.IndexHigh || actual.IndexLow != expected.IndexLow)
            throw new InvalidOperationException();
    }

    private static string NormalizeLocalPath(string path) =>
        path.StartsWith(ExtendedPrefix, StringComparison.OrdinalIgnoreCase) ? path[ExtendedPrefix.Length..] : path;

    private static void VerifyFinalPath(SafeFileHandle handle, string canonicalPath)
    {
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity ||
            !string.Equals(buffer.ToString(), ExtendedPrefix + canonicalPath,
                StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
    }

    private static void CheckSchema()
    {
        const string pipe = "whisperdesk-vad-00000000000000000000000000000000";
        var canonicalArguments = new[] { "diagnose-loader-canonical", "--pipe", pipe, "--parent-pid", "1" };
        var extendedArguments = new[] { "diagnose-loader-extended", "--pipe", pipe, "--parent-pid", "1" };
        Require(VadInitializationDiagnostic.ArgumentsAreValid(canonicalArguments, "diagnose-loader-canonical"));
        Require(VadInitializationDiagnostic.ArgumentsAreValid(extendedArguments, "diagnose-loader-extended"));
        Require(!VadInitializationDiagnostic.ArgumentsAreValid(canonicalArguments, "diagnose-loader-extended"));
        Require(!VadInitializationDiagnostic.ArgumentsAreValid(extendedArguments, "diagnose-loader-canonical"));
        Require(!VadInitializationDiagnostic.ArgumentsAreValid(
            ["diagnose-loader-unknown", "--pipe", pipe, "--parent-pid", "1"],
            "diagnose-loader-canonical"));

        var preLoadIdentityFailures = new[]
        {
            ("vcruntime140.dll", "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"vcruntime140.dll\",\"Win32Error\":null,\"LoadedCount\":0}"),
            ("vcruntime140_1.dll", "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"vcruntime140_1.dll\",\"Win32Error\":null,\"LoadedCount\":0}"),
            ("msvcp140.dll", "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"msvcp140.dll\",\"Win32Error\":null,\"LoadedCount\":0}"),
            ("msvcp140_1.dll", "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"msvcp140_1.dll\",\"Win32Error\":null,\"LoadedCount\":0}"),
            ("onnxruntime_providers_shared.dll", "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"onnxruntime_providers_shared.dll\",\"Win32Error\":null,\"LoadedCount\":0}"),
            ("onnxruntime.dll", "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"onnxruntime.dll\",\"Win32Error\":null,\"LoadedCount\":0}")
        };
        foreach (var (library, expectedJson) in preLoadIdentityFailures)
        {
            var (body, exitCode) = Report(new(1, "canonical", "identity-failed", library, null, 0));
            Require(exitCode == 2);
            Require(Encoding.UTF8.GetString(body) == expectedJson);
        }

        var valid = new[]
        {
            new LoaderEnvelope(1, "canonical", "loaded", null, null, 6),
            new LoaderEnvelope(1, "extended", "loaded", null, null, 6),
            new LoaderEnvelope(1, "canonical", "load-failed", Pins[0].Name, 126, 0),
            new LoaderEnvelope(1, "canonical", "load-failed", Pins[5].Name, int.MaxValue, 5),
            new LoaderEnvelope(1, "canonical", "setup-failed", null, null, 0),
            new LoaderEnvelope(1, "canonical", "preloaded", Pins[5].Name, null, 0),
            new LoaderEnvelope(1, "canonical", "identity-failed", Pins[0].Name, null, 0),
            new LoaderEnvelope(1, "canonical", "identity-failed", Pins[5].Name, null, 5)
        };
        var maximum = 0;
        foreach (var envelope in valid)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(envelope);
            Require(ValidateEnvelope(body, envelope.Mode));
            maximum = Math.Max(maximum, body.Length);
        }
        Require(maximum > 0 && maximum <= MaximumFrameBytes);

        // This is maximal for the fixed valid schema: canonical is the longer mode,
        // load-failed plus Int32.MinValue is the longest error-bearing phase/value,
        // and this is the longest known library at its required next-pin count.
        const string expectedMaximal = "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"load-failed\",\"Library\":\"onnxruntime_providers_shared.dll\",\"Win32Error\":-2147483648,\"LoadedCount\":4}";
        var (maximalBody, maximalExitCode) = Report(new(1, "canonical", "load-failed",
            "onnxruntime_providers_shared.dll", int.MinValue, 4));
        Require(maximalExitCode == 2);
        Require(maximalBody.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(expectedMaximal)));
        Require(maximalBody.Length <= MaximumFrameBytes);
        Require(!ValidateEnvelope(JsonSerializer.SerializeToUtf8Bytes(valid[0]), "extended"));

        var invalid = new[]
        {
            "{\"Schema\":\"1\",\"Mode\":\"canonical\",\"Phase\":\"loaded\",\"Library\":null,\"Win32Error\":null,\"LoadedCount\":6}",
            "{\"Schema\":1,\"Mode\":\"other\",\"Phase\":\"loaded\",\"Library\":null,\"Win32Error\":null,\"LoadedCount\":6}",
            "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"other\",\"Library\":null,\"Win32Error\":null,\"LoadedCount\":6}",
            "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"loaded\",\"Library\":\"unknown.dll\",\"Win32Error\":null,\"LoadedCount\":6}",
            "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"loaded\",\"Library\":null,\"Win32Error\":0,\"LoadedCount\":6}",
            "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"load-failed\",\"Library\":\"vcruntime140_1.dll\",\"Win32Error\":126,\"LoadedCount\":0}",
            "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"onnxruntime.dll\",\"Win32Error\":null,\"LoadedCount\":4}",
            "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":null,\"Win32Error\":null,\"LoadedCount\":0}",
            "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"unknown.dll\",\"Win32Error\":null,\"LoadedCount\":0}",
            "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"vcruntime140.dll\",\"Win32Error\":5,\"LoadedCount\":0}",
            "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"vcruntime140.dll\",\"Win32Error\":null,\"LoadedCount\":-1}",
            "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"identity-failed\",\"Library\":\"onnxruntime.dll\",\"Win32Error\":null,\"LoadedCount\":6}",
            "{\"Schema\":1,\"Mode\":\"canonical\",\"Phase\":\"setup-failed\",\"Library\":null,\"Win32Error\":null,\"LoadedCount\":0,\"Extra\":true}"
        };
        foreach (var json in invalid) Require(!ValidateEnvelope(Encoding.UTF8.GetBytes(json), "canonical"));
    }

    private static bool ValidateEnvelope(byte[] body, string expectedMode)
    {
        try
        {
            if (body.Length is <= 0 or > MaximumFrameBytes) return false;
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.EnumerateObject().Select(property => property.Name).Order().SequenceEqual(
                    new[] { "Library", "LoadedCount", "Mode", "Phase", "Schema", "Win32Error" })) return false;
            if (root.GetProperty("Schema").ValueKind != JsonValueKind.Number ||
                !root.GetProperty("Schema").TryGetInt32(out var schema) || schema != 1) return false;
            if (root.GetProperty("Mode").ValueKind != JsonValueKind.String) return false;
            var mode = root.GetProperty("Mode").GetString();
            if (mode != expectedMode || mode is not ("canonical" or "extended")) return false;
            if (root.GetProperty("Phase").ValueKind != JsonValueKind.String) return false;
            var phase = root.GetProperty("Phase").GetString();
            if (phase is not ("loaded" or "load-failed" or "setup-failed" or "preloaded" or "identity-failed"))
                return false;
            var libraryElement = root.GetProperty("Library");
            if (libraryElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.String)) return false;
            var library = libraryElement.ValueKind == JsonValueKind.Null ? null : libraryElement.GetString();
            var libraryIndex = Array.FindIndex(Pins, pin => pin.Name == library);
            if (library is not null && libraryIndex < 0) return false;
            var errorElement = root.GetProperty("Win32Error");
            if (errorElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Number)) return false;
            int? error = null;
            if (errorElement.ValueKind == JsonValueKind.Number)
            {
                if (!errorElement.TryGetInt32(out var parsedError)) return false;
                error = parsedError;
            }
            var countElement = root.GetProperty("LoadedCount");
            if (countElement.ValueKind != JsonValueKind.Number ||
                !countElement.TryGetInt32(out var count) || count is < 0 or > 6) return false;

            return phase switch
            {
                "loaded" => library is null && error is null && count == 6,
                "load-failed" => libraryIndex == count && error.HasValue && count is >= 0 and <= 5,
                "setup-failed" => library is null && error is null && count == 0,
                "preloaded" => libraryIndex >= 0 && error is null && count == 0,
                "identity-failed" => libraryIndex >= 0 && error is null && count is >= 0 and <= 5 &&
                    (count == 0 || libraryIndex == count),
                _ => false
            };
        }
        catch
        {
            return false;
        }
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException();
    }

    private sealed record LoaderEnvelope(
        int Schema, string Mode, string Phase, string? Library, int? Win32Error, int LoadedCount);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInfo
    {
        public uint Attributes;
        public long Creation;
        public long Access;
        public long Write;
        public uint Volume;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Links;
        public uint IndexHigh;
        public uint IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string path, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file, StringBuilder buffer, uint size, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryExW(string path, nint reserved, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetModuleFileNameW(nint module, StringBuilder path, int length);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfo info);
}
