using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
internal sealed class PrivateStageFixture
{
    internal string Root { get; }
    internal VadRuntimeDescriptor Descriptor { get; }
    internal PrivateStageFixture()
    {
        var manifest = ManifestTests.Manifest();
        if (manifest.Length != 38626 || Convert.ToHexString(SHA256.HashData(manifest)) != ManifestTests.Pin.ToUpperInvariant()) throw new IOException();
        using var document = JsonDocument.Parse(manifest);
        var payload = new Dictionary<string, byte[]> { ["manifest.json"] = manifest };
        foreach (var entry in document.RootElement.GetProperty("files").EnumerateArray())
        {
            var relative = entry.GetProperty("path").GetString()!;
            var bytes = File.ReadAllBytes(Path.Combine(ManifestTests.SourceStage, relative));
            if (bytes.LongLength != entry.GetProperty("bytes").GetInt64() || Convert.ToHexString(SHA256.HashData(bytes)) != entry.GetProperty("sha256").GetString()!.ToUpperInvariant()) throw new IOException();
            payload.Add(relative, bytes);
        }
        Root = CreatePrivateFiles(payload);
        Descriptor = ManifestTests.Approved(Root, Identity(Root));
    }
    // Synthetic helper boundary only: this does not create a runtime approval/descriptor.
    internal static string CreateHelper()
    {
        var source = ManifestTests.Repo + "/.tools/task-16d-helper-publish";
        return CreatePrivateFiles(Directory.GetFiles(source).ToDictionary(path => Path.GetFileName(path)!, File.ReadAllBytes));
    }
    internal static string CreatePrivateEmptyRoot() => CreatePrivateFiles(new Dictionary<string, byte[]>());
    private static string CreatePrivateFiles(Dictionary<string, byte[]> payload)
    {
        var root = Path.GetFullPath(ManifestTests.Repo + "/.tools/task-16d-private-" + Guid.NewGuid().ToString("N"));
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!.Value;
        var descriptor = new RawSecurityDescriptor($"O:{user}G:{user}D:P(A;;FA;;;{user})(A;;FA;;;SY)(A;;FA;;;BA)");
        var binary = new byte[descriptor.BinaryLength]; descriptor.GetBinaryForm(binary, 0);
        var pin = GCHandle.Alloc(binary, GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = pin.AddrOfPinnedObject() };
            // CREATE_NEW / CreateDirectory collision failure; never mutate an existing ACL.
            if (!CreateDirectoryW(root, ref attributes)) throw new IOException();
            var made = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
            foreach (var (relative, bytes) in payload)
            {
                var target = Path.Combine(root, relative); var directory = Path.GetDirectoryName(target)!;
                var chain = new Stack<string>();
                while (!made.Contains(directory)) { chain.Push(directory); directory = Path.GetDirectoryName(directory)!; }
                while (chain.TryPop(out var next)) { if (!CreateDirectoryW(next, ref attributes)) throw new IOException(); made.Add(next); }
                using var handle = CreateFileW(target, 0xc0000000, 0, ref attributes, 1, 0, 0);
                if (handle.IsInvalid) throw new IOException();
                using var stream = new FileStream(handle, FileAccess.ReadWrite); stream.Write(bytes); stream.Flush(true);
            }
        }
        finally { pin.Free(); }
        return root;
    }
    internal static VadRootIdentity Identity(string root)
    {
        using var handle = File.OpenHandle(root, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, (FileOptions)0x02000000);
        if (!GetFileInformationByHandle(handle, out var info)) throw new IOException();
        return new(info.Volume, ((ulong)info.High << 32) | info.Low);
    }
    internal static void WriteEvidence(string text)
    {
        using var identity = WindowsIdentity.GetCurrent(); var user = identity.User!.Value;
        var descriptor = new RawSecurityDescriptor($"O:{user}G:{user}D:P(A;;FA;;;{user})(A;;FA;;;SY)(A;;FA;;;BA)");
        var binary = new byte[descriptor.BinaryLength]; descriptor.GetBinaryForm(binary, 0);
        var pin = GCHandle.Alloc(binary, GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = pin.AddrOfPinnedObject() };
            var path = Path.GetFullPath(ManifestTests.Repo + "/.tools/task-16d-evidence-" + Guid.NewGuid().ToString("N") + ".txt");
            using var handle = CreateFileW(path, 0xc0000000, 0, ref attributes, 1, 0, 0);
            if (handle.IsInvalid) throw new IOException();
            using var stream = new FileStream(handle, FileAccess.ReadWrite);
            stream.Write(System.Text.Encoding.UTF8.GetBytes(text)); stream.Flush(true);
        }
        finally { pin.Free(); }
    }
    internal void AddPrivateDirectory(string name, bool junction)
    {
        using var identity = WindowsIdentity.GetCurrent(); var user = identity.User!.Value;
        var descriptor = new RawSecurityDescriptor($"O:{user}G:{user}D:P(A;;FA;;;{user})(A;;FA;;;SY)(A;;FA;;;BA)");
        var binary = new byte[descriptor.BinaryLength]; descriptor.GetBinaryForm(binary, 0);
        var pin = GCHandle.Alloc(binary, GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = pin.AddrOfPinnedObject() };
            var path = Path.Combine(Root, name);
            if (name != "extra" || !CreateDirectoryW(path, ref attributes)) throw new IOException();
            if (!junction) return;
            // Junction targets only this new fixture's own native directory; no privileges/ACL changes.
            using var handle = CreateFileW(path, 0x40000000, 7, ref attributes, 3, 0x02200000, 0);
            if (handle.IsInvalid) throw new IOException();
            var substitute = System.Text.Encoding.Unicode.GetBytes(@"\??\" + Path.Combine(Root, "Runtime", "Vad", "native"));
            var print = System.Text.Encoding.Unicode.GetBytes(Path.Combine(Root, "Runtime", "Vad", "native"));
            var data = new byte[16 + substitute.Length + 2 + print.Length + 2];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data, 0xa0000003);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), checked((ushort)(data.Length - 8)));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), checked((ushort)substitute.Length));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), checked((ushort)(substitute.Length + 2)));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), checked((ushort)print.Length));
            substitute.CopyTo(data, 16); print.CopyTo(data, 18 + substitute.Length);
            if (!DeviceIoControl(handle, 0x900a4, data, data.Length, 0, 0, out _, 0)) throw new IOException();
        }
        finally { pin.Free(); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { internal int Size; internal nint Descriptor; internal int Inherit; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct Info { internal uint Attributes; internal long Created, Accessed, Written; internal uint Volume, SizeHigh, SizeLow, Links, High, Low; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateDirectoryW(string path, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, ref SecurityAttributes attributes, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info info);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputBytes, nint output, int outputBytes, out int returned, nint overlapped);
}
