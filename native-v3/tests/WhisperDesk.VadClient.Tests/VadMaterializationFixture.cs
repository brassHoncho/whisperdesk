using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Reflection;
using WhisperDesk.Core;
using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
internal sealed class VadMaterializationFixture : IDisposable
{
    private readonly List<string> _reparsePaths = [];
    private readonly List<string> _fileReparsePaths = [];
    private readonly bool _extendedFixtureIo;
    private static readonly string[] Required =
    [
        "host/WhisperDesk.VadHost.exe", "host/WhisperDesk.VadHost.dll", "host/WhisperDesk.VadHost.deps.json", "host/WhisperDesk.VadHost.runtimeconfig.json",
        "host/WhisperDesk.Vad.dll", "host/WhisperDesk.Vad.Protocol.dll", "host/Microsoft.ML.OnnxRuntime.dll", "host/System.Numerics.Tensors.dll",
        "host/hostfxr.dll", "host/hostpolicy.dll", "host/coreclr.dll", "host/clrjit.dll", "host/clrgc.dll", "host/clrgcexp.dll", "host/System.Private.CoreLib.dll",
        "native/onnxruntime.dll", "native/onnxruntime_providers_shared.dll", "native/msvcp140.dll", "native/msvcp140_1.dll", "native/vcruntime140.dll", "native/vcruntime140_1.dll",
        "model/silero-v6.2.1.onnx", "notices/DotNet-LICENSE.TXT", "notices/DotNet-THIRD-PARTY-NOTICES.TXT",
        "notices/ONNX-Runtime-LICENSE.txt", "notices/ONNX-Runtime-ThirdPartyNotices.txt", "notices/Silero-VAD-LICENSE.txt"
    ];

    internal VadMaterializationFixture() : this(actualApprovedClosure: false, largePayloadBytes: 0, longPaths: false) { }

    private VadMaterializationFixture(bool actualApprovedClosure, int largePayloadBytes, bool longPaths)
    {
        var scratch = Environment.GetEnvironmentVariable("WHISPERDESK_E3V2_SCRATCH") ?? throw new InvalidOperationException("WHISPERDESK_E3V2_SCRATCH is required.");
        var parent = Path.GetFullPath(scratch);
        if (longPaths)
        {
            var segment = 0;
            while (Path.Combine(parent, "fixture-" + new string('0', 32), "destination").Length <= 270)
                parent = Path.Combine(parent, $"unicode-{segment++:D2}-тест-" + new string('x', 48));
        }
        _extendedFixtureIo = longPaths;
        Root = Path.Combine(parent, "fixture-" + Guid.NewGuid().ToString("N"));
        AppBase = Path.Combine(Root, "app");
        SourceRoot = Path.Combine(AppBase, "WhisperDesk.VadPreview");
        Destination = Path.Combine(Root, "destination");
        Directory.CreateDirectory(Io(SourceRoot));
        Directory.CreateDirectory(Io(Destination));
        ProcessPath = Path.Combine(AppBase, "WhisperDesk.App.exe");
        File.WriteAllBytes(Io(ProcessPath), [1, 3, 5, 7]);

        if (actualApprovedClosure)
        {
            var approvalBytes = Resource("WhisperDesk.VadClient.Tests.VadCatalog.approval.json");
            var manifestBytes = Resource("WhisperDesk.VadClient.Tests.VadCatalog.manifest.json");
            if (Convert.ToHexString(SHA256.HashData(approvalBytes)) != "43FB68160EDD323F812D5E1BAC9862D10B73B6C50C4029C7708205883664582B" ||
                Convert.ToHexString(SHA256.HashData(manifestBytes)) != "248A8292FA335D1D349187DD6A379B72AE42BBC4FACC7D0239A72934113356A0") throw new IOException("Actual approval pins changed.");
            var catalog = VadApprovedCatalog.ParseForTests(approvalBytes, SHA256.HashData(approvalBytes), manifestBytes);
            File.WriteAllBytes(Io(Path.Combine(SourceRoot, "manifest.json")), manifestBytes);
            foreach (var entry in catalog.Entries)
            {
                var source = Path.Combine(ManifestTests.Repo, ".tools/task-16c-p2c1/candidate", entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                using (var stream = File.OpenRead(source))
                    if (stream.Length != entry.Bytes || Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant() != entry.Sha256) throw new IOException("Current approved source pin changed.");
                var target = Path.Combine(SourceRoot, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Io(Path.GetDirectoryName(target)!));
                File.Copy(source, Io(target));
            }
            Approval = VadSourceApproval.FromCatalog(catalog);
            return;
        }

        var entries = new List<VadRuntimeEntry>();
        foreach (var required in Required)
        {
            var relative = "Runtime/Vad/" + required;
            var bytes = largePayloadBytes > 0 && required == "model/silero-v6.2.1.onnx"
                ? Enumerable.Repeat((byte)0x5a, largePayloadBytes).ToArray()
                : Encoding.UTF8.GetBytes("fixture:" + relative);
            var path = Path.Combine(SourceRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Io(Path.GetDirectoryName(path)!));
            File.WriteAllBytes(Io(path), bytes);
            entries.Add(new(relative, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()));
        }

        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            scope = "development-stage; release admission and VC redistribution review pending",
            files = entries.Select(entry => new { path = entry.RelativePath, bytes = entry.Bytes, sha256 = entry.Sha256 })
        });
        File.WriteAllBytes(Io(Path.Combine(SourceRoot, "manifest.json")), manifest);
        Approval = VadSourceApproval.CreateSyntheticTestOnly(
            "engineering-preview", "vad-dev-preview-v1", "x64", "WhisperDesk.VadPreview",
            new string('a', 40), manifest, entries);
    }

    internal string Root { get; }
    internal string AppBase { get; }
    internal string SourceRoot { get; }
    internal string Destination { get; }
    internal string ProcessPath { get; }
    internal VadSourceApproval Approval { get; }

    internal static VadMaterializationFixture CreateActualApprovedClosure() => new(actualApprovedClosure: true, largePayloadBytes: 0, longPaths: false);
    internal static VadMaterializationFixture CreateLargeSyntheticClosure(int payloadBytes) =>
        new(actualApprovedClosure: false, largePayloadBytes: payloadBytes, longPaths: false);
    internal static VadMaterializationFixture CreateLongPathSyntheticClosure() =>
        new(actualApprovedClosure: false, largePayloadBytes: 0, longPaths: true);

    internal VadApplicationSourceTestContext Context(
        string? channel = null,
        string? architecture = null,
        string? appBase = null,
        string? processPath = null,
        VadSourceIoTestObserver? observer = null) =>
        new(Approval.WithTestOnlyOverrides(channel, architecture), appBase ?? AppBase, processPath ?? ProcessPath,
            System.Runtime.InteropServices.Architecture.X64, observer);

    internal string SourcePath(string relative) => Path.Combine(SourceRoot, relative.Replace('/', Path.DirectorySeparatorChar));

    internal void ReplaceWithHardLink(string relative)
    {
        var original = SourcePath(relative);
        var backing = Path.Combine(Root, "hardlink-backing.bin");
        File.Copy(original, backing);
        File.Delete(original);
        if (!CreateHardLinkW(original, backing, 0)) throw new IOException("Hardlink fixture creation failed.");
    }

    internal void ReplaceDirectoryWithJunction(string relative)
    {
        var junction = SourcePath(relative);
        var target = Path.Combine(Root, "junction-target-" + Guid.NewGuid().ToString("N"));
        Directory.Move(junction, target);
        CreateJunction(junction, target);
    }

    internal VadApplicationSourceTestContext ContextThroughJunctionAncestor()
    {
        var alias = Path.Combine(Root, "ancestor-alias");
        CreateJunction(alias, Root);
        return new(Approval, Path.Combine(alias, "app"), Path.Combine(alias, "app", "WhisperDesk.App.exe"), System.Runtime.InteropServices.Architecture.X64);
    }

    internal void ReplaceDestinationWithJunction()
    {
        var target = Path.Combine(Root, "destination-target-" + Guid.NewGuid().ToString("N"));
        Directory.Move(Destination, target);
        CreateJunction(Destination, target);
    }

    internal (bool Created, int Win32Error) TryReplaceFileWithUnprivilegedSymbolicLink(string relative)
    {
        const uint allowUnprivilegedCreate = 0x2;
        var link = SourcePath(relative);
        var target = Path.Combine(Root, "file-symlink-target.bin");
        File.Move(link, target);
        var created = CreateSymbolicLinkW(link, target, allowUnprivilegedCreate);
        var error = created ? 0 : Marshal.GetLastWin32Error();
        if (created) _fileReparsePaths.Add(link);
        else File.Move(target, link);
        File.WriteAllText(
            Path.Combine(Environment.GetEnvironmentVariable("WHISPERDESK_E3V2_SCRATCH")!, "file-symlink-capability.txt"),
            $"api=CreateSymbolicLinkW\nflags=0x{allowUnprivilegedCreate:x}\ncreated={created}\nwin32Error={error}\n");
        return (created, error);
    }

    internal string CreatePrivateCrashLeftReservation()
    {
        var area = Path.Combine(Destination, "vad-materialization");
        CreateDirectoryWithSddl(area, PrivateSddl());
        var reservation = Path.Combine(area, "reservation");
        using var handle = CreateFileWithSddl(reservation, PrivateSddl());
        return reservation;
    }

    internal string CreatePermissiveMaterializationArea()
    {
        var area = Path.Combine(Destination, "vad-materialization");
        CreateDirectoryWithSddl(area, $"O:{CurrentUser()}G:{CurrentUser()}D:P(A;;FA;;;WD)");
        return area;
    }

    public void Dispose()
    {
        var scratch = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.GetEnvironmentVariable("WHISPERDESK_E3V2_SCRATCH")!));
        var root = Path.GetFullPath(Root);
        if (!root.StartsWith(scratch + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new IOException("Fixture cleanup escaped task scratch.");
        foreach (var reparse in _fileReparsePaths.OrderByDescending(path => path.Length)) if (File.Exists(reparse)) File.Delete(reparse);
        foreach (var reparse in _reparsePaths.OrderByDescending(path => path.Length)) if (Directory.Exists(reparse)) Directory.Delete(reparse, false);
        if (Directory.Exists(Io(root)) && (File.GetAttributes(Io(root)) & FileAttributes.ReparsePoint) == 0) Directory.Delete(Io(root), true);
    }

    private string Io(string path) => _extendedFixtureIo ? @"\\?\" + path : path;

    private static string CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new IOException("Fixture identity unavailable.");
    }

    private static string PrivateSddl()
    {
        var user = CurrentUser();
        return $"O:{user}G:{user}D:P(A;;FA;;;{user})(A;;FA;;;SY)(A;;FA;;;BA)";
    }

    private static void CreateDirectoryWithSddl(string path, string sddl)
    {
        var bytes = DescriptorBytes(sddl);
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var attributes = new FixtureSecurityAttributes { Size = Marshal.SizeOf<FixtureSecurityAttributes>(), Descriptor = pin.AddrOfPinnedObject() };
            if (!CreateDirectoryWithSecurity(path, ref attributes)) throw new IOException($"Fixture directory creation failed: {Marshal.GetLastWin32Error()}.");
        }
        finally { pin.Free(); }
    }

    private static SafeFileHandle CreateFileWithSddl(string path, string sddl)
    {
        var bytes = DescriptorBytes(sddl);
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var attributes = new FixtureSecurityAttributes { Size = Marshal.SizeOf<FixtureSecurityAttributes>(), Descriptor = pin.AddrOfPinnedObject() };
            var handle = CreateFileWithSecurity(path, 0x80000000 | 0x40000000 | 0x00010000, 1, ref attributes, 1, 0, 0);
            if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new IOException($"Fixture file creation failed: {error}."); }
            return handle;
        }
        finally { pin.Free(); }
    }

    private static byte[] DescriptorBytes(string sddl)
    {
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private void CreateJunction(string junction, string target)
    {
        if (!CreateDirectoryW(junction, 0)) throw new IOException("Junction directory creation failed.");
        _reparsePaths.Add(junction);
        using var handle = CreateFileW(junction, 0x40000000, 7, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid) throw new IOException("Junction handle creation failed.");
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        var print = Encoding.Unicode.GetBytes(target);
        var data = new byte[16 + substitute.Length + 2 + print.Length + 2];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0xa0000003);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), checked((ushort)(data.Length - 8)));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), checked((ushort)substitute.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), checked((ushort)(substitute.Length + 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), checked((ushort)print.Length));
        substitute.CopyTo(data, 16); print.CopyTo(data, 18 + substitute.Length);
        if (!DeviceIoControl(handle, 0x900a4, data, data.Length, 0, 0, out _, 0)) throw new IOException("Junction creation failed.");
    }

    private static byte[] Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new InvalidOperationException(name);
        using var memory = new MemoryStream(); stream.CopyTo(memory); return memory.ToArray();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, nint securityAttributes);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, nint securityAttributes);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateSymbolicLinkW(string symlinkFileName, string targetFileName, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct FixtureSecurityAttributes { internal int Size; internal nint Descriptor; internal int Inherit; }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryWithSecurity(string path, ref FixtureSecurityAttributes attributes);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileWithSecurity(
        string path, uint access, uint share, ref FixtureSecurityAttributes attributes, uint creation, uint flags, nint template);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputBytes, nint output, int outputBytes, out int returned, nint overlapped);
}
