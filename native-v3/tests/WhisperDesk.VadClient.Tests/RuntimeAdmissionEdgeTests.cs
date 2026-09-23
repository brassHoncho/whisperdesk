using System.Runtime.Versioning;
using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
public sealed class RuntimeAdmissionEdgeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extra_or_reparse_directory_is_rejected_before_launch(bool reparse)
    {
        var stage = new PrivateStageFixture(); stage.AddPrivateDirectory("extra", reparse);
        if (reparse) Assert.True((File.GetAttributes(Path.Combine(stage.Root, "extra")) & FileAttributes.ReparsePoint) != 0);
        using var lease = new VadRuntimeLease(stage.Descriptor);
        await Assert.ThrowsAsync<IOException>(() => lease.VerifyAsync(default));
    }
    [Fact]
    public async Task Actual_filename_case_change_is_rejected()
    {
        var stage = new PrivateStageFixture();
        var model = Path.Combine(stage.Root, "Runtime", "Vad", "model", "silero-v6.2.1.onnx");
        File.Move(model, Path.Combine(Path.GetDirectoryName(model)!, "SILERO-V6.2.1.ONNX"));
        using var lease = new VadRuntimeLease(stage.Descriptor);
        await Assert.ThrowsAsync<IOException>(() => lease.VerifyAsync(default));
    }
    [Fact]
    public async Task Cancellation_retains_partial_handles_until_observed_disposal()
    {
        var stage = new PrivateStageFixture(); var lease = new VadRuntimeLease(stage.Descriptor);
        using var cancellation = new CancellationTokenSource();
        var verification = lease.VerifyAsync(cancellation.Token); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => verification);
        Assert.Throws<IOException>(() => Directory.Move(stage.Root, stage.Root + "-moved"));
        lease.Dispose();
        Directory.Move(stage.Root, stage.Root + "-moved");
        Assert.True(Directory.Exists(stage.Root + "-moved"));
    }
}
