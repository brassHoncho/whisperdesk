using System.Runtime.InteropServices;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class CaptureArtifactLongPathTests
{
    private static readonly byte[] SyntheticBytes = [0x16, 0xe3, 0x03, 0x11, 0x5a, 0xc7];
    private static readonly byte[] ReplacementBytes = [0x72, 0x65, 0x70, 0x6c, 0x61, 0x63, 0x65];

    [Fact]
    public async Task RetryLeaseProtectsRealCaptureAt301CharacterCanonicalPath()
    {
        using var fixture = new LongPathFixture();
        var sessionDirectory = fixture.CreateDirectoryWithLength(223);
        var artifact = await fixture.CreateStoppedCaptureAsync(sessionDirectory);
        var expected = File.ReadAllBytes(artifact.Path);

        Assert.Equal(301, artifact.Path.Length);
        using (CaptureArtifactCleanup.LockForRetry(artifact))
        {
            Assert.Equal(expected, File.ReadAllBytes(artifact.Path));
            Assert.Throws<IOException>(() =>
            {
                using var _ = File.Open(artifact.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            });
            Assert.Throws<IOException>(() => File.Delete(artifact.Path));
        }

        using (File.Open(artifact.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.Equal(expected, File.ReadAllBytes(artifact.Path));
    }

    [Fact]
    public async Task DeleteRemovesOnlyRealCaptureAt301CharacterCanonicalPath()
    {
        using var fixture = new LongPathFixture();
        var sessionDirectory = fixture.CreateDirectoryWithLength(223);
        var artifact = await fixture.CreateStoppedCaptureAsync(sessionDirectory);

        Assert.Equal(301, artifact.Path.Length);
        Assert.Equal(ArtifactCleanupResult.Deleted, CaptureArtifactCleanup.Delete(artifact));
        Assert.False(File.Exists(artifact.Path));
    }

    [Fact]
    public void RetryAndDeleteWorkWhenCanonicalParentIs280Characters()
    {
        using var fixture = new LongPathFixture();
        var parent = fixture.CreateDirectoryWithLength(280);
        var retryArtifact = fixture.CreateSyntheticArtifact(parent, "retry.wav", SyntheticBytes);
        var deleteArtifact = fixture.CreateSyntheticArtifact(parent, "delete.wav", ReplacementBytes);

        using (CaptureArtifactCleanup.LockForRetry(retryArtifact))
        {
            Assert.Equal(SyntheticBytes, File.ReadAllBytes(retryArtifact.Path));
            Assert.Throws<IOException>(() => File.Delete(retryArtifact.Path));
        }
        using (File.Open(retryArtifact.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }

        Assert.Equal(ArtifactCleanupResult.Deleted, CaptureArtifactCleanup.Delete(deleteArtifact));
        Assert.False(File.Exists(deleteArtifact.Path));
        Assert.Equal(SyntheticBytes, File.ReadAllBytes(retryArtifact.Path));
    }

    [Fact]
    public void WrongIdentityRejectsRetryAndPreservesLongPathBytes()
    {
        using var fixture = new LongPathFixture();
        var parent = fixture.CreateDirectoryWithLength(280);
        var artifact = fixture.CreateSyntheticArtifact(parent, "identity.wav", SyntheticBytes);
        var wrongIdentity = artifact with { FileIndex = artifact.FileIndex + 1 };

        var error = Assert.Throws<TranscriptionException>(() => CaptureArtifactCleanup.LockForRetry(wrongIdentity));
        Assert.Equal(TranscriptionErrorCode.AudioInvalid, error.Code);
        Assert.Equal(ArtifactCleanupResult.Preserved, CaptureArtifactCleanup.Delete(wrongIdentity));
        Assert.Equal(SyntheticBytes, File.ReadAllBytes(artifact.Path));
    }

    [Fact]
    public async Task ReplacementAtLongCapturedPathIsRejectedAndBothFilesRemainUnchanged()
    {
        using var fixture = new LongPathFixture();
        var sessionDirectory = fixture.CreateDirectoryWithLength(223);
        var artifact = await fixture.CreateStoppedCaptureAsync(sessionDirectory);
        var originalBytes = File.ReadAllBytes(artifact.Path);
        var originalPath = artifact.Path + ".original";
        File.Move(artifact.Path, originalPath);
        File.WriteAllBytes(artifact.Path, ReplacementBytes);

        var error = Assert.Throws<TranscriptionException>(() => CaptureArtifactCleanup.LockForRetry(artifact));
        Assert.Equal(TranscriptionErrorCode.AudioInvalid, error.Code);
        Assert.Equal(ArtifactCleanupResult.Preserved, CaptureArtifactCleanup.Delete(artifact));
        Assert.Equal(originalBytes, File.ReadAllBytes(originalPath));
        Assert.Equal(ReplacementBytes, File.ReadAllBytes(artifact.Path));
    }

    [Fact]
    public void HardLinkedLongArtifactIsRejectedAndBothAliasesRemainUnchanged()
    {
        using var fixture = new LongPathFixture();
        var parent = fixture.CreateDirectoryWithLength(280);
        var artifact = fixture.CreateSyntheticArtifact(parent, "hard-link.wav", SyntheticBytes);
        var alias = Path.Combine(parent, "hard-link-alias.wav");
        Assert.True(CreateHardLink(Extended(alias), Extended(artifact.Path), IntPtr.Zero),
            $"CreateHardLink failed: {Marshal.GetLastWin32Error()}");

        var error = Assert.Throws<TranscriptionException>(() => CaptureArtifactCleanup.LockForRetry(artifact));
        Assert.Equal(TranscriptionErrorCode.AudioInvalid, error.Code);
        Assert.Equal(ArtifactCleanupResult.Preserved, CaptureArtifactCleanup.Delete(artifact));
        Assert.Equal(SyntheticBytes, File.ReadAllBytes(artifact.Path));
        Assert.Equal(SyntheticBytes, File.ReadAllBytes(alias));
    }

    [Theory]
    [InlineData(InvalidPathKind.AlreadyExtended)]
    [InlineData(InvalidPathKind.DotTraversal)]
    [InlineData(InvalidPathKind.AlternateStream)]
    public void InvalidCanonicalSpellingRejectsRetryAndPreservesDeletion(InvalidPathKind kind)
    {
        using var fixture = new LongPathFixture();
        var parent = fixture.CreateDirectoryWithLength(280);
        var artifact = fixture.CreateSyntheticArtifact(parent, "canonical.wav", SyntheticBytes);
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(child);
        var invalidPath = kind switch
        {
            InvalidPathKind.AlreadyExtended => Extended(artifact.Path),
            InvalidPathKind.DotTraversal => Path.Combine(child, "..", Path.GetFileName(artifact.Path)),
            InvalidPathKind.AlternateStream => artifact.Path + ":stream",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var invalid = artifact with { Path = invalidPath };

        var error = Assert.Throws<TranscriptionException>(() => CaptureArtifactCleanup.LockForRetry(invalid));
        Assert.Equal(TranscriptionErrorCode.AudioInvalid, error.Code);
        Assert.Equal(ArtifactCleanupResult.Preserved, CaptureArtifactCleanup.Delete(invalid));
        Assert.Equal(SyntheticBytes, File.ReadAllBytes(artifact.Path));
    }

    public enum InvalidPathKind
    {
        AlreadyExtended,
        DotTraversal,
        AlternateStream,
    }

    private sealed class LongPathFixture : IDisposable
    {
        private readonly string _ownedBase;

        internal LongPathFixture()
        {
            _ownedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            Root = Path.Combine(_ownedBase, $"whisperdesk-e3p3-{Guid.NewGuid():N}");
            DemandOwned(Root);
            Directory.CreateDirectory(Root);
        }

        private string Root { get; }

        internal string CreateDirectoryWithLength(int expectedLength)
        {
            var path = Root;
            while (path.Length < expectedLength)
            {
                var remaining = expectedLength - path.Length;
                if (remaining < 2) throw new InvalidOperationException("Exact directory length cannot be represented safely.");
                var componentLength = Math.Min(80, remaining - 1);
                if (remaining - componentLength - 1 == 1) componentLength--;
                path = Path.Combine(path, new string((char)('a' + (path.Length % 20)), componentLength));
            }
            Assert.Equal(expectedLength, path.Length);
            DemandOwned(path);
            Directory.CreateDirectory(path);
            return path;
        }

        internal async Task<CaptureArtifact> CreateStoppedCaptureAsync(string sessionDirectory)
        {
            var spool = await CaptureSpool.CreateAsync(Guid.NewGuid(), sessionDirectory);
            try
            {
                spool.Append(spool.SessionId, new float[] { 0.125f, -0.25f, 0.5f });
                return (await spool.StopAsync()).Artifact;
            }
            finally
            {
                await spool.DisposeAsync();
            }
        }

        internal CaptureArtifact CreateSyntheticArtifact(string parent, string name, byte[] bytes)
        {
            var path = Path.Combine(parent, name);
            DemandOwned(path);
            File.WriteAllBytes(path, bytes);
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return CaptureHandleIdentityReader.Read(handle).ToArtifact();
        }

        public void Dispose()
        {
            DemandOwned(Root);
            if (Directory.Exists(Extended(Root))) Directory.Delete(Extended(Root), recursive: true);
        }

        private void DemandOwned(string path)
        {
            var full = Path.GetFullPath(path);
            var relative = Path.GetRelativePath(_ownedBase, full);
            if (Path.IsPathFullyQualified(relative) || relative == ".." || relative.StartsWith("..\\", StringComparison.Ordinal))
                throw new InvalidOperationException("Fixture cleanup path escaped its owned temporary root.");
            if (!string.Equals(full, Root, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Fixture path escaped its unique owned root.");
        }
    }

    private static string Extended(string canonicalPath) => @"\\?\" + canonicalPath;

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);
}

#if CAPTURE_LONG_PATH_APPHOST
public static class CaptureLongPathProcessRunner
{
    public static async Task<int> Main()
    {
        var expectedProcessPath = Path.Combine(AppContext.BaseDirectory, "WhisperDesk.Capture.PathTests.exe");
        var processPath = Environment.ProcessPath;
        Console.WriteLine($"processPath={processPath}");
        Console.WriteLine("canonicalSessionDirectoryLength=223 expectedCapturePathLength=301 canonicalSyntheticParentLength=280");
        if (!string.Equals(processPath, expectedProcessPath, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"APPHOST/FAIL expectedProcessPath={expectedProcessPath}");
            return 1;
        }

        var cases = new (string Name, Func<Task> Run)[]
        {
            (nameof(CaptureArtifactLongPathTests.RetryLeaseProtectsRealCaptureAt301CharacterCanonicalPath),
                () => new CaptureArtifactLongPathTests().RetryLeaseProtectsRealCaptureAt301CharacterCanonicalPath()),
            (nameof(CaptureArtifactLongPathTests.DeleteRemovesOnlyRealCaptureAt301CharacterCanonicalPath),
                () => new CaptureArtifactLongPathTests().DeleteRemovesOnlyRealCaptureAt301CharacterCanonicalPath()),
            (nameof(CaptureArtifactLongPathTests.RetryAndDeleteWorkWhenCanonicalParentIs280Characters),
                () => Run(() => new CaptureArtifactLongPathTests().RetryAndDeleteWorkWhenCanonicalParentIs280Characters())),
            (nameof(CaptureArtifactLongPathTests.WrongIdentityRejectsRetryAndPreservesLongPathBytes),
                () => Run(() => new CaptureArtifactLongPathTests().WrongIdentityRejectsRetryAndPreservesLongPathBytes())),
            (nameof(CaptureArtifactLongPathTests.ReplacementAtLongCapturedPathIsRejectedAndBothFilesRemainUnchanged),
                () => new CaptureArtifactLongPathTests().ReplacementAtLongCapturedPathIsRejectedAndBothFilesRemainUnchanged()),
            (nameof(CaptureArtifactLongPathTests.HardLinkedLongArtifactIsRejectedAndBothAliasesRemainUnchanged),
                () => Run(() => new CaptureArtifactLongPathTests().HardLinkedLongArtifactIsRejectedAndBothAliasesRemainUnchanged())),
            ($"{nameof(CaptureArtifactLongPathTests.InvalidCanonicalSpellingRejectsRetryAndPreservesDeletion)}({CaptureArtifactLongPathTests.InvalidPathKind.AlreadyExtended})",
                () => Run(() => new CaptureArtifactLongPathTests().InvalidCanonicalSpellingRejectsRetryAndPreservesDeletion(CaptureArtifactLongPathTests.InvalidPathKind.AlreadyExtended))),
            ($"{nameof(CaptureArtifactLongPathTests.InvalidCanonicalSpellingRejectsRetryAndPreservesDeletion)}({CaptureArtifactLongPathTests.InvalidPathKind.DotTraversal})",
                () => Run(() => new CaptureArtifactLongPathTests().InvalidCanonicalSpellingRejectsRetryAndPreservesDeletion(CaptureArtifactLongPathTests.InvalidPathKind.DotTraversal))),
            ($"{nameof(CaptureArtifactLongPathTests.InvalidCanonicalSpellingRejectsRetryAndPreservesDeletion)}({CaptureArtifactLongPathTests.InvalidPathKind.AlternateStream})",
                () => Run(() => new CaptureArtifactLongPathTests().InvalidCanonicalSpellingRejectsRetryAndPreservesDeletion(CaptureArtifactLongPathTests.InvalidPathKind.AlternateStream))),
        };

        var passed = 0;
        foreach (var testCase in cases)
        {
            try
            {
                await testCase.Run();
                passed++;
                Console.WriteLine($"{testCase.Name}/PASS");
            }
            catch (Exception error)
            {
                Console.WriteLine($"{testCase.Name}/FAIL");
                Console.WriteLine(error);
            }
        }

        var failed = cases.Length - passed;
        Console.WriteLine($"TOTAL total={cases.Length} passed={passed} failed={failed}");
        return failed == 0 ? 0 : 1;
    }

    private static Task Run(Action action)
    {
        action();
        return Task.CompletedTask;
    }
}
#endif
