using System.Security.Principal;

namespace WhisperDesk.Windows;

/// <summary>Cross-build exclusion for a data root; acquire and release on the initial STA.</summary>
public sealed class ResidentRootLease : IDisposable
{
    private readonly Mutex _mutex;
    private readonly FileStream _file;
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private bool _disposed;

    private ResidentRootLease(Mutex mutex, FileStream file) { _mutex = mutex; _file = file; }

    public static ResidentRootLease? TryAcquire(string rootKey, string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootKey);
        // The identity is a fixed ASCII hash, never an arbitrary path or mutex name.
        if (rootKey.Length != 64 || !rootKey.All(Uri.IsHexDigit))
            throw new ArgumentException("A canonical data-root hash is required.", nameof(rootKey));
        if (!Path.IsPathFullyQualified(dataRoot)) throw new ArgumentException("An absolute data folder is required.", nameof(dataRoot));
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User?.Value
            ?? throw new InvalidOperationException("The Windows user could not be identified.");
        var mutex = new Mutex(false, @"Global\WhisperDesk.Native.Root." + user + "." + rootKey.ToUpperInvariant());
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) { mutex.Dispose(); return null; }
            RejectLinkedAncestors(dataRoot);
            Directory.CreateDirectory(dataRoot);
            RejectLinkedAncestors(dataRoot);
            var path = Path.Combine(dataRoot, ".resident.lock");
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The resident ownership file cannot be a link.");
            }
            catch (FileNotFoundException) { }
            // A permanent empty file has no stale-owner state. The open handle is
            // the lock, including when another path alias produces a different hash.
            var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new(mutex, file);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            if (acquired) mutex.ReleaseMutex();
            mutex.Dispose();
            return null;
        }
        catch
        {
            if (acquired) mutex.ReleaseMutex();
            mutex.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (Environment.CurrentManagedThreadId != _threadId)
            throw new InvalidOperationException("Release data ownership on its original thread.");
        _file.Dispose();
        _mutex.ReleaseMutex();
        _mutex.Dispose();
        _disposed = true;
    }

    private static void RejectLinkedAncestors(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            try
            {
                if ((File.GetAttributes(directory.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The resident data folder cannot use directory links.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
