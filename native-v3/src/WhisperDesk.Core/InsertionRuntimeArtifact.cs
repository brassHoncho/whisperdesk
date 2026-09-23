using System.Security.Cryptography;

namespace WhisperDesk.Core;

public sealed class InsertionRuntimeArtifact : IDisposable
{
    public const string PinnedSha256 = "B548FDCC24310E3038210548DD2B02E81A8C459F0058D09CA11E737120ECC2A6";
    public const long PinnedBytes = 317440;
    public const string PinnedRelativePath = "native-v3/artifacts/insertion/build-42bc11032a334120bd854262c73056d0/insertion-host.exe";
    private const long MaximumBytes = 8 * 1024 * 1024;
    private readonly CaptureDirectoryLease _directoryLease;
    private readonly FileStream _file;
    private bool _disposed;

    private InsertionRuntimeArtifact(string helperPath, CaptureDirectoryLease directoryLease, FileStream file)
    {
        HelperPath = helperPath;
        _directoryLease = directoryLease;
        _file = file;
    }

    public string HelperPath { get; }

    public static Task<InsertionRuntimeArtifact> OpenAsync(string helperPath, CancellationToken cancellationToken = default) =>
        OpenExpectedAsync(helperPath, PinnedSha256, PinnedBytes, cancellationToken);

    internal static async Task<InsertionRuntimeArtifact> OpenExpectedAsync(string helperPath, string expectedSha256,
        long expectedBytes, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(helperPath);
        if (!Path.IsPathFullyQualified(helperPath) || helperPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(helperPath), "insertion-host.exe", StringComparison.OrdinalIgnoreCase) ||
            expectedBytes is <= 0 or > MaximumBytes || expectedSha256.Length != 64)
            throw new InvalidDataException("The insertion runtime artifact is invalid.");

        var fullPath = Path.GetFullPath(helperPath);
        var parent = Path.GetDirectoryName(fullPath) ?? throw new InvalidDataException("The insertion runtime artifact has no parent.");
        CaptureDirectoryLease? directoryLease = null;
        FileStream? file = null;
        try
        {
            directoryLease = CaptureDirectoryLease.Acquire(parent);
            file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var identity = CaptureHandleIdentityReader.Read(file.SafeFileHandle);
            if ((identity.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                identity.NumberOfLinks != 1 || identity.FileSize != (ulong)expectedBytes ||
                !string.Equals(identity.FinalPath, fullPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The insertion runtime artifact identity is invalid.");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            long total = 0;
            while (true)
            {
                var read = await file.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                total = checked(total + read);
                if (total > MaximumBytes) throw new InvalidDataException("The insertion runtime artifact exceeds its bound.");
                hash.AppendData(buffer, 0, read);
            }
            if (total != expectedBytes || !CryptographicOperations.FixedTimeEquals(
                    hash.GetHashAndReset(), Convert.FromHexString(expectedSha256)))
                throw new InvalidDataException("The insertion runtime artifact hash is invalid.");
            file.Position = 0;
            return new(fullPath, directoryLease, file);
        }
        catch
        {
            file?.Dispose();
            directoryLease?.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _file.Dispose();
        _directoryLease.Dispose();
    }
}
