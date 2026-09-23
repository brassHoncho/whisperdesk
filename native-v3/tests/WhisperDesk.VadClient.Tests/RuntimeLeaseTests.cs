using System.Runtime.Versioning;
using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
public sealed class RuntimeLeaseTests
{
    [Fact]
    public async Task CompleteStartupCategoriesAreLockedUntilLeaseRelease()
    {
        var fixture = new PrivateStageFixture();
        using var lease = new VadRuntimeLease(fixture.Descriptor);
        await lease.VerifyAsync(CancellationToken.None); lease.Recheck();
        foreach (var relative in new[] { "manifest.json", "Runtime/Vad/host/WhisperDesk.VadHost.exe", "Runtime/Vad/host/WhisperDesk.VadHost.dll",
            "Runtime/Vad/host/coreclr.dll", "Runtime/Vad/host/WhisperDesk.VadHost.deps.json", "Runtime/Vad/host/WhisperDesk.VadHost.runtimeconfig.json",
            "Runtime/Vad/native/onnxruntime.dll", "Runtime/Vad/model/silero-v6.2.1.onnx", "Runtime/Vad/notices/Silero-VAD-LICENSE.txt" })
            Assert.Throws<IOException>(() => { using var writer = File.Open(Path.Combine(fixture.Root, relative), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); });
        Assert.Throws<IOException>(() => Directory.Move(fixture.Root, fixture.Root + "-moved"));
        lease.Dispose();
        using var released = File.Open(Path.Combine(fixture.Root, "Runtime/Vad/host/WhisperDesk.VadHost.exe"), FileMode.Open, FileAccess.Write, FileShare.Read);
    }
    [Fact]
    public async Task BroadInheritedOriginalCandidateIsRejectedWithoutChangingIt()
    {
        var descriptor = ManifestTests.Approved(identity: PrivateStageFixture.Identity(ManifestTests.SourceStage));
        using var lease = new VadRuntimeLease(descriptor);
        await Assert.ThrowsAsync<IOException>(() => lease.VerifyAsync(CancellationToken.None));
    }
    [Theory]
    [InlineData("Runtime/Vad/host/WhisperDesk.VadHost.exe")][InlineData("Runtime/Vad/host/WhisperDesk.VadHost.dll")]
    [InlineData("Runtime/Vad/host/coreclr.dll")][InlineData("Runtime/Vad/host/WhisperDesk.VadHost.runtimeconfig.json")]
    [InlineData("Runtime/Vad/native/onnxruntime.dll")][InlineData("Runtime/Vad/model/silero-v6.2.1.onnx")]
    public async Task ChangedApprovedStartupBytesAreRejected(string relative)
    {
        var fixture = new PrivateStageFixture();
        var original = File.ReadAllBytes(Path.Combine(fixture.Root, relative));
        using (var file = File.OpenWrite(Path.Combine(fixture.Root, relative))) file.WriteByte((byte)(original[0] ^ 1));
        using var lease = new VadRuntimeLease(fixture.Descriptor);
        await Assert.ThrowsAsync<IOException>(() => lease.VerifyAsync(CancellationToken.None));
    }
    [Fact]
    public async Task RootIdentitySubstitutionIsRejected()
    {
        var fixture = new PrivateStageFixture();
        using var lease = new VadRuntimeLease(ManifestTests.Approved(fixture.Root, new(1, 1)));
        await Assert.ThrowsAsync<IOException>(() => lease.VerifyAsync(CancellationToken.None));
    }
}
