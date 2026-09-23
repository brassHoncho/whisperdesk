using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class ExpectedTargetNativeTests
{
    [Fact]
    public async Task RealHelperNegotiatesExpectedCaptureAndRefusesAnImpossibleInvocationIdentity()
    {
        var helper = Environment.GetEnvironmentVariable("WHISPERDESK_INSERTION_REAL_HOST");
        Assert.False(string.IsNullOrWhiteSpace(helper), "Use test-ux-preview.ps1 -Mode InsertionTests -InsertionStage with a current native build.");
        Assert.True(File.Exists(helper));
        // PID zero is rejected before launching; max PID plus these impossible
        // HWNDs cannot identify an eligible real desktop control. No text is sent.
        var settings = new WindowsInsertionSettings(Path.GetFullPath(helper), [],
            dispatchMode: InsertionDispatchMode.TargetAddressedEdit,
            expectedTarget: new(1, 1, uint.MaxValue, 1, uint.MaxValue));
        await using var adapter = await WindowsInsertionAdapter.StartAsync(settings, default);
        var result = await adapter.CaptureOriginalAsync(new(Guid.NewGuid(), 1, Guid.NewGuid(), 1000), default);
        Assert.IsType<CaptureRefused>(result);
        await adapter.DisposeAsync();
        Assert.True(adapter.OrderlyShutdownAcknowledged);
    }

    [Fact]
    public async Task SyntheticPeerReceivesTheNegotiatedExpectedCaptureForm()
    {
        var helper = Environment.GetEnvironmentVariable("WHISPERDESK_INSERTION_FAKE_HOST");
        Assert.False(string.IsNullOrWhiteSpace(helper));
        var settings = new WindowsInsertionSettings(Path.GetFullPath(helper), [],
            dispatchMode: InsertionDispatchMode.TargetAddressedEdit,
            expectedTarget: new(1, 2, 3, 4, 5));
        await using var adapter = await WindowsInsertionAdapter.StartAsync(settings, default);
        Assert.IsType<Captured>(await adapter.CaptureOriginalAsync(new(Guid.NewGuid(), 1, Guid.NewGuid(), 1000), default));
        await adapter.DisposeAsync();
        Assert.True(adapter.OrderlyShutdownAcknowledged);
    }
}
