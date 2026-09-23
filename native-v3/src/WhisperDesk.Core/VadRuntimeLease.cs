using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.Core;

internal interface IVadRuntimeLease : IDisposable
{
    Task VerifyAsync(CancellationToken token);
    void Recheck();
}

[SupportedOSPlatform("windows")]
internal sealed class VadRuntimeLease(VadRuntimeDescriptor descriptor) : IVadRuntimeLease
{
    private readonly List<Held> _held = [];
    private HashSet<string>? _expected;
    private bool _started, _verified, _releaseAttempted, _releaseFailed;

    public async Task VerifyAsync(CancellationToken token)
    {
        if (_started || _releaseAttempted) throw new IOException("VAD lease unavailable.");
        _started = true; token.ThrowIfCancellationRequested();
        var root = Acquire(descriptor.StageRoot, true);
        if (root.Identity != descriptor.RootIdentity) throw new IOException("VAD root anchor rejected.");
        var manifest = Acquire(Path.Combine(descriptor.StageRoot, "manifest.json"), false);
        if (manifest.Stream!.Length != descriptor.ManifestBytes) throw new IOException("VAD manifest rejected.");
        var bytes = new byte[descriptor.ManifestBytes];
        await manifest.Stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        var entries = descriptor.ParseManifest(bytes);
        _expected = new(StringComparer.Ordinal) { descriptor.StageRoot, Path.Combine(descriptor.StageRoot, "manifest.json") };
        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var path = Path.Combine(descriptor.StageRoot, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            _expected.Add(path);
            var parent = Path.GetDirectoryName(path)!;
            while (parent != descriptor.StageRoot) { directories.Add(parent); _expected.Add(parent); parent = Path.GetDirectoryName(parent)!; }
        }
        foreach (var path in directories.OrderBy(p => p.Length).ThenBy(p => p, StringComparer.Ordinal)) { token.ThrowIfCancellationRequested(); Acquire(path, true); }
        ValidateEntrySet();
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var file = Acquire(Path.Combine(descriptor.StageRoot, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)), false);
            if (file.Stream!.Length != entry.Bytes || !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(file.Stream, token).ConfigureAwait(false), Convert.FromHexString(entry.Sha256)))
                throw new IOException("VAD runtime bytes rejected.");
        }
        token.ThrowIfCancellationRequested(); _verified = true; Recheck();
    }

    public void Recheck()
    {
        if (!_verified || _releaseAttempted) throw new IOException("VAD lease unavailable.");
        foreach (var held in _held)
            if (VadRuntimeSecurity.ValidateHeld(held.Handle, held.Path, held.Directory) != held.Identity || held.Identity.Volume != descriptor.RootIdentity.Volume)
                throw new IOException("VAD held identity changed.");
        if (_held[0].Identity != descriptor.RootIdentity) throw new IOException("VAD root anchor rejected.");
        ValidateEntrySet();
    }

    private Held Acquire(string path, bool directory)
    {
        var held = new Held(path, directory, VadRuntimeSecurity.OpenHeld(path, directory));
        _held.Add(held); // Publish before verification or FileStream construction can throw.
        held.Identity = VadRuntimeSecurity.ValidateHeld(held.Handle, path, directory);
        if (held.Identity.Volume != descriptor.RootIdentity.Volume) throw new IOException("VAD volume rejected.");
        if (!directory) held.Stream = new FileStream(held.Handle, FileAccess.Read);
        return held;
    }
    private void ValidateEntrySet()
    {
        var actual = new HashSet<string>(StringComparer.Ordinal) { descriptor.StageRoot };
        var pending = new Stack<string>(); pending.Push(descriptor.StageRoot);
        while (pending.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || !actual.Add(path) || !_expected!.Contains(path)) throw new IOException("VAD runtime entry set rejected.");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
            }
        }
        if (!actual.SetEquals(_expected!)) throw new IOException("VAD runtime entry set rejected.");
    }
    public void Dispose()
    {
        if (!_releaseAttempted)
        {
            _releaseAttempted = true;
            for (var index = _held.Count - 1; index >= 0; index--)
                try { if (_held[index].Stream is { } stream) stream.Dispose(); else _held[index].Handle.Dispose(); }
                catch { _releaseFailed = true; }
        }
        if (_releaseFailed) throw new IOException("VAD lease release unconfirmed.");
    }
    private sealed class Held(string path, bool directory, SafeFileHandle handle)
    {
        internal string Path { get; } = path;
        internal bool Directory { get; } = directory;
        internal SafeFileHandle Handle { get; } = handle;
        internal FileStream? Stream;
        internal VadRootIdentity Identity;
    }
}
