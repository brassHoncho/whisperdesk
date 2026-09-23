using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.Core;

internal sealed class VadSourceFileAccess : IDisposable
{
    private const uint FileReadAttributes = 0x80;
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 1;
    private const uint FileShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagOverlapped = 0x40000000;
    private readonly List<Held> _held = [];
    private readonly Dictionary<string, Held> _byRelative = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expected;
    private readonly string _sourceRoot;
    private readonly VadSourceIoTestObserver? _observer;
    private bool _disposed;

    private VadSourceFileAccess(string sourceRoot, HashSet<string> expected, VadSourceIoTestObserver? observer)
    {
        _sourceRoot = sourceRoot;
        _expected = expected;
        _observer = observer;
    }

    internal static VadSourceFileAccess Open(
        string applicationBase,
        string processPath,
        string sourceRoot,
        VadSourceApproval approval,
        VadSourceIoTestObserver? observer)
    {
        DemandLocal(applicationBase);
        var expected = BuildExpected(sourceRoot, approval.Entries);
        var access = new VadSourceFileAccess(sourceRoot, expected, observer);
        try
        {
            foreach (var ancestor in Ancestors(applicationBase)) access.Acquire(ancestor, true, null);
            access.Acquire(processPath, false, null);
            foreach (var directory in expected.Where(Directory.Exists).OrderBy(PathDepth).ThenBy(path => path, StringComparer.OrdinalIgnoreCase))
                access.Acquire(directory, true, null);
            access.Acquire(Path.Combine(sourceRoot, "manifest.json"), false, "manifest.json");
            foreach (var entry in approval.Entries)
                access.Acquire(Path.Combine(sourceRoot, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)), false, entry.RelativePath);
            access.ValidateLengthsAndManifest(approval);
            access.ValidateClosure();
            access.Recheck();
            return access;
        }
        catch
        {
            access.Dispose();
            throw;
        }
    }

    internal static string CanonicalLocalPath(string path, bool directory)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32767 || path.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path))
            throw new IOException("VAD source path rejected.");
        var supplied = directory ? Path.TrimEndingDirectorySeparator(path) : path;
        var full = Path.GetFullPath(path);
        if (directory) full = Path.TrimEndingDirectorySeparator(full);
        if (!string.Equals(supplied, full, StringComparison.Ordinal)) throw new IOException("VAD source path rejected.");
        var native = VadNativePath.ForIo(full);
        if (directory ? !Directory.Exists(native) : !File.Exists(native)) throw new IOException("VAD source path rejected.");
        DemandLocal(full);
        return full;
    }

    internal static bool IsWithin(string parent, string path) => path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal async Task<long> CopyVerifiedAsync(string relative, Stream destination, long expectedBytes, string expectedSha256, CancellationToken token)
    {
        if (_disposed || !_byRelative.TryGetValue(relative, out var held) || held.Stream is null) throw new IOException("VAD source unavailable.");
        held.Stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long delivered = 0;
        while (delivered < expectedBytes)
        {
            token.ThrowIfCancellationRequested();
            var requested = (int)Math.Min(buffer.Length, expectedBytes - delivered);
            var read = await held.Stream.ReadAsync(buffer.AsMemory(0, requested), token).ConfigureAwait(false);
            _observer?.ObserveRead(requested, read);
            if (read == 0) throw new IOException("VAD source bytes rejected.");
            hash.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            delivered = checked(delivered + read);
        }
        token.ThrowIfCancellationRequested();
        var excess = await held.Stream.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false);
        _observer?.ObserveRead(1, excess);
        if (excess != 0 ||
            !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(expectedSha256)))
            throw new IOException("VAD source bytes rejected.");
        return delivered;
    }

    internal void Recheck()
    {
        if (_disposed) throw new IOException("VAD source unavailable.");
        foreach (var held in _held)
        {
            var current = CaptureHandleIdentityReader.Read(held.Handle);
            ValidateIdentity(current, held.Path, held.Directory);
            if (!current.IsSameFile(held.Identity) || current.VolumeSerialNumber != _held[0].Identity.VolumeSerialNumber)
                throw new IOException("VAD source identity changed.");
        }
        ValidateClosure();
    }

    private void ValidateLengthsAndManifest(VadSourceApproval approval)
    {
        var manifest = approval.GetManifestBytes();
        var held = _byRelative["manifest.json"];
        if (held.Identity.FileSize != (ulong)manifest.Length) throw new IOException("VAD source manifest rejected.");
        var actual = new byte[manifest.Length];
        held.Stream!.ReadExactly(actual);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(actual), SHA256.HashData(manifest)) ||
            !CryptographicOperations.FixedTimeEquals(actual, manifest)) throw new IOException("VAD source manifest rejected.");
        held.Stream.Position = 0;
        foreach (var entry in approval.Entries)
            if (_byRelative[entry.RelativePath].Identity.FileSize != checked((ulong)entry.Bytes)) throw new IOException("VAD source bytes rejected.");
    }

    private Held Acquire(string path, bool directory, string? relative)
    {
        if (_held.Count >= 1024) throw new IOException("VAD source bound exceeded.");
        path = directory ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : Path.GetFullPath(path);
        var handle = CreateFileW(VadNativePath.ForIo(path), directory ? FileReadAttributes : GenericRead,
            directory ? FileShareRead | FileShareWrite : FileShareRead, 0, OpenExisting,
            FileFlagOpenReparsePoint | (directory ? FileFlagBackupSemantics : FileFlagOverlapped), 0);
        if (handle.IsInvalid) { handle.Dispose(); throw new IOException("VAD source handle unavailable."); }
        var held = new Held(path, directory, handle);
        _held.Add(held);
        held.Identity = CaptureHandleIdentityReader.Read(handle);
        ValidateIdentity(held.Identity, path, directory);
        if (_held.Count > 1 && held.Identity.VolumeSerialNumber != _held[0].Identity.VolumeSerialNumber) throw new IOException("VAD source volume rejected.");
        if (!directory) held.Stream = new FileStream(handle, FileAccess.Read, 128 * 1024, isAsync: true);
        if (relative is not null) _byRelative.Add(relative, held);
        return held;
    }

    private void ValidateClosure()
    {
        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _sourceRoot };
        var pending = new Stack<string>();
        pending.Push(_sourceRoot);
        while (pending.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                _observer?.ObserveEnumeration();
                if (actual.Count >= _expected.Count || !actual.Add(path) || !_expected.Contains(path)) throw new IOException("VAD source closure rejected.");
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) throw new IOException("VAD source closure rejected.");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
            }
        }
        if (!actual.SetEquals(_expected)) throw new IOException("VAD source closure rejected.");
    }

    private static HashSet<string> BuildExpected(string root, IReadOnlyList<VadRuntimeEntry> entries)
    {
        if (entries.Count is < 1 or > 512) throw new IOException("VAD source bound exceeded.");
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root, Path.Combine(root, "manifest.json") };
        foreach (var entry in entries)
        {
            var path = Path.GetFullPath(Path.Combine(root, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsWithin(root, path) || !expected.Add(path)) throw new IOException("VAD source path rejected.");
            for (var parent = Path.GetDirectoryName(path)!; !string.Equals(parent, root, StringComparison.OrdinalIgnoreCase); parent = Path.GetDirectoryName(parent)!)
            {
                if (!IsWithin(root, parent)) throw new IOException("VAD source path rejected.");
                expected.Add(parent);
            }
        }
        return expected;
    }

    private static IEnumerable<string> Ancestors(string path)
    {
        var chain = new Stack<string>();
        for (DirectoryInfo? current = new(path); current is not null; current = current.Parent)
        {
            if (chain.Count >= 256) throw new IOException("VAD source ancestor bound exceeded.");
            chain.Push(Path.TrimEndingDirectorySeparator(current.FullName));
        }
        while (chain.TryPop(out var item)) yield return item;
    }

    private static int PathDepth(string path) => path.Count(c => c == Path.DirectorySeparatorChar);

    private static void ValidateIdentity(CaptureHandleIdentity identity, string expectedPath, bool directory)
    {
        var isDirectory = (identity.Attributes & FileAttributes.Directory) != 0;
        if (identity.VolumeSerialNumber == 0 || identity.FileIndex == 0 || isDirectory != directory ||
            (identity.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            !string.Equals(Path.TrimEndingDirectorySeparator(identity.FinalPath), Path.TrimEndingDirectorySeparator(expectedPath), StringComparison.OrdinalIgnoreCase) ||
            (!directory && identity.NumberOfLinks != 1)) throw new IOException("VAD source identity rejected.");
    }

    private static void DemandLocal(string path)
    {
        var root = Path.GetPathRoot(path) ?? throw new IOException("VAD source path rejected.");
        var type = new DriveInfo(root).DriveType;
        if (type is DriveType.Network or DriveType.CDRom or DriveType.NoRootDirectory or DriveType.Unknown) throw new IOException("VAD source path rejected.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (var index = _held.Count - 1; index >= 0; index--)
        {
            if (_held[index].Stream is { } stream) stream.Dispose();
            else _held[index].Handle.Dispose();
        }
        _held.Clear();
        _byRelative.Clear();
    }

    private sealed class Held(string path, bool directory, SafeFileHandle handle)
    {
        internal string Path { get; } = path;
        internal bool Directory { get; } = directory;
        internal SafeFileHandle Handle { get; } = handle;
        internal CaptureHandleIdentity Identity;
        internal FileStream? Stream;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
}
