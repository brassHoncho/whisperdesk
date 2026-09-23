using System.Security.Cryptography;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class HarperArtifactManifestTests
{
    [Fact]
    public void ProductionAdmissionRequiresExactPinnedIdentityAndAbsolutePath()
    {
        Assert.Throws<GrammarValidationException>(() => new HarperArtifactManifest(
            "relative.exe", HarperArtifactManifest.PinnedVersion,
            HarperArtifactManifest.PinnedExecutableSize, HarperArtifactManifest.PinnedExecutableSha256));
        Assert.Throws<GrammarValidationException>(() => new HarperArtifactManifest(
            Path.GetFullPath("wrong.exe"), "2.6.1",
            HarperArtifactManifest.PinnedExecutableSize, HarperArtifactManifest.PinnedExecutableSha256));
    }

    [Fact]
    public void VerifyRejectsMissingOrHashMismatchedArtifactWithoutLaunching()
    {
        var missing = new HarperArtifactManifest(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe"),
            HarperArtifactManifest.PinnedVersion, HarperArtifactManifest.PinnedExecutableSize,
            HarperArtifactManifest.PinnedExecutableSha256);
        Assert.Equal(GrammarReason.RuntimeUnavailable, missing.Verify().Reason);

        var path = Path.Combine(Path.GetTempPath(), "grammar-manifest-" + Guid.NewGuid() + ".exe");
        try
        {
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            var result = missing.WithExecutablePath(path).Verify();
            Assert.False(result.IsValid);
            Assert.DoesNotContain(path, result.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }
}
