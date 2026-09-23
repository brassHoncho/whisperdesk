using System.Security.Cryptography;
using System.Text.Json;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class InsertionPreviewArtifactTests
{
    [Fact]
    public async Task ValidManifestAcceptsFakeExecutablesAndDisposalReleasesLeases()
    {
        using var fixture = new Fixture();
        fixture.WriteManifest();

        var artifacts = await InsertionPreviewArtifacts.OpenAsync(fixture.Root);
        try
        {
            Assert.Equal(Path.Combine(fixture.Root, "insertion-preview-host.exe"), artifacts.HelperPath);
            Assert.Equal(Path.Combine(fixture.Root, "insertion-preview-target.exe"), artifacts.TargetPath);
            Assert.False(CanOpenForReplacement(artifacts.HelperPath));
            Assert.False(CanOpenForReplacement(artifacts.TargetPath));
        }
        finally
        {
            artifacts.Dispose();
        }

        Assert.True(CanOpenForReplacement(artifacts.HelperPath));
        Assert.True(CanOpenForReplacement(artifacts.TargetPath));
    }

    [Theory]
    [InlineData("sha256")]
    [InlineData("bytes")]
    public async Task TamperedManifestIsRejectedAndAnyAcquiredLeasesAreReleased(string field)
    {
        using var fixture = new Fixture();
        fixture.WriteManifest(field);

        await Assert.ThrowsAnyAsync<Exception>(() => InsertionPreviewArtifacts.OpenAsync(fixture.Root));

        Assert.True(CanOpenForReplacement(fixture.HostPath));
        Assert.True(CanOpenForReplacement(fixture.TargetPath));
    }

    [Fact]
    public async Task MissingRoleIsRejectedAndFilesRemainOpenable()
    {
        using var fixture = new Fixture();
        fixture.WriteManifest(missingTargetRole: true);

        await Assert.ThrowsAnyAsync<Exception>(() => InsertionPreviewArtifacts.OpenAsync(fixture.Root));

        Assert.True(CanOpenForReplacement(fixture.HostPath));
        Assert.True(CanOpenForReplacement(fixture.TargetPath));
    }

    private static bool CanOpenForReplacement(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _hostBytes = [0x48, 0x4f, 0x53, 0x54, 0x00, 0x01];
        private readonly byte[] _targetBytes = [0x54, 0x41, 0x52, 0x47, 0x45, 0x54, 0x00, 0x02];

        internal Fixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "whisperdesk-preview-artifacts-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            HostPath = Path.Combine(Root, "insertion-preview-host.exe");
            TargetPath = Path.Combine(Root, "insertion-preview-target.exe");
            File.WriteAllBytes(HostPath, _hostBytes);
            File.WriteAllBytes(TargetPath, _targetBytes);
        }

        internal string Root { get; }
        internal string HostPath { get; }
        internal string TargetPath { get; }

        internal void WriteManifest(string? tamperField = null, bool missingTargetRole = false)
        {
            var files = new[]
            {
                Entry("host", Path.GetFileName(HostPath), _hostBytes),
                Entry(missingTargetRole ? "other" : "target", Path.GetFileName(TargetPath), _targetBytes),
            };

            if (tamperField is not null)
            {
                var target = files[1];
                files[1] = tamperField == "sha256"
                    ? target with { Sha256 = new string('0', 64) }
                    : target with { Bytes = target.Bytes + 1 };
            }

            var manifest = new
            {
                schemaVersion = 1,
                architecture = "x64",
                profile = "insertion-engineering-preview",
                files,
            };
            File.WriteAllText(Path.Combine(Root, "preview-inputs.json"), JsonSerializer.Serialize(manifest,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        }

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }

        private static ManifestEntry Entry(string role, string name, byte[] bytes) =>
            new(role, name, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());

        private sealed record ManifestEntry(string role, string name, long Bytes, string Sha256);
    }
}
