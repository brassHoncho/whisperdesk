using WhisperDesk.Windows;
using Xunit;

public sealed class AudioGraphSourceStateTests
{
    [Fact]
    public async Task ActualAdapterStopClosesFramesButKeepsFaultNotificationsUntilDisposal()
    {
        // Constructing the adapter does not create AudioGraph or enumerate/request a microphone.
        await using var source = new AudioGraphRecorderSource();
        var faults = 0; var frames = 0;
        source.CallbackState.Monitor(() => faults++);
        source.CallbackState.OpenFrameAdmission();
        source.CallbackState.ProcessFrame(() => frames++);
        await source.StopAsync();
        source.CallbackState.ProcessFrame(() => frames++);
        source.CallbackState.SignalFault(); // same latch called by the real graph/device handlers
        source.CallbackState.SignalFault();
        Assert.Equal(1, faults); Assert.Equal(1, frames);
        await source.DisposeAsync();
        source.CallbackState.SignalFault();
        Assert.Equal(1, faults);
    }

    [Fact]
    public async Task DisposedActualAdapterRejectsStaleNotification()
    {
        await using var source = new AudioGraphRecorderSource();
        var faults = 0;
        source.CallbackState.Monitor(() => faults++);
        await source.StopAsync(); await source.DisposeAsync();
        source.CallbackState.SignalFault();
        Assert.Equal(0, faults);
    }
}
