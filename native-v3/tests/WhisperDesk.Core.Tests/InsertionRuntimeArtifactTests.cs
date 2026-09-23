using System.Security.Cryptography;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class InsertionRuntimeArtifactTests
{
    [Fact]
    public async Task VerifiedFixtureIsHeldAgainstReplacementUntilDisposed()
    {
        using var fixture = Fixture.Create("verified");
        var lease = await InsertionRuntimeArtifact.OpenExpectedAsync(fixture.Path, fixture.Hash, fixture.Bytes);
        Assert.Equal(Path.GetFullPath(fixture.Path), lease.HelperPath);
        Assert.Throws<IOException>(() => File.Open(fixture.Path, FileMode.Open, FileAccess.Write, FileShare.None));
        lease.Dispose();
        using var writable = File.Open(fixture.Path, FileMode.Open, FileAccess.Write, FileShare.None);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative/insertion-host.exe")]
    [InlineData("C:\\temp\\wrong.exe")]
    public async Task RejectsInvalidPaths(string path) =>
        await Assert.ThrowsAnyAsync<Exception>(() => InsertionRuntimeArtifact.OpenExpectedAsync(path, new string('0', 64), 1));

    [Fact]
    public async Task RejectsWrongHashSizeAndOversizeBeforeReturningLease()
    {
        using var fixture = Fixture.Create("content");
        await Assert.ThrowsAsync<InvalidDataException>(() => InsertionRuntimeArtifact.OpenExpectedAsync(
            fixture.Path, new string('0', 64), fixture.Bytes));
        await Assert.ThrowsAsync<InvalidDataException>(() => InsertionRuntimeArtifact.OpenExpectedAsync(
            fixture.Path, fixture.Hash, fixture.Bytes + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => InsertionRuntimeArtifact.OpenExpectedAsync(
            fixture.Path, fixture.Hash, 8 * 1024 * 1024 + 1));
    }

    private sealed class Fixture : IDisposable
    {
        private Fixture(string directory, string path, string hash, long bytes) =>
            (Directory, Path, Hash, Bytes) = (directory, path, hash, bytes);
        internal string Directory { get; }
        internal string Path { get; }
        internal string Hash { get; }
        internal long Bytes { get; }
        internal static Fixture Create(string text)
        {
            var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wd-insertion-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(directory);
            var path = System.IO.Path.Combine(directory, "insertion-host.exe");
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            File.WriteAllBytes(path, bytes);
            return new(directory, path, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length);
        }
        public void Dispose() { try { System.IO.Directory.Delete(Directory, true); } catch { } }
    }
}
