using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class NativeExitFlowTests
{
    [Fact]
    public async Task SuccessfulExitRunsSettingsRecorderAndRetirementInOrder()
    {
        var stages = new List<string>();
        var flow = new NativeExitFlow();

        var result = await flow.RunAsync(
            () => AddAsync(stages, "settings"),
            () => AddAsync(stages, "recorder"),
            () => AddAsync(stages, "retire"));

        Assert.True(result.Completed);
        Assert.True(result.RecorderStopped);
        Assert.Null(result.Attention);
        Assert.Equal(new[] { "settings", "recorder", "retire" }, stages);
    }

    [Fact]
    public async Task SettingsFailureStillStopsRecorderButDoesNotRetire()
    {
        var stages = new List<string>();
        var flow = new NativeExitFlow();

        var result = await flow.RunAsync(
            () => FailAsync(stages, "settings", "page failed"),
            () => AddAsync(stages, "recorder"),
            () => AddAsync(stages, "retire"));

        Assert.False(result.Completed);
        Assert.True(result.RecorderStopped);
        Assert.Contains("Settings cleanup: page failed", result.Attention);
        Assert.Equal(new[] { "settings", "recorder" }, stages);
    }

    [Fact]
    public async Task RecorderFailurePreventsRetirementAfterPageSettles()
    {
        var stages = new List<string>();
        var flow = new NativeExitFlow();

        var result = await flow.RunAsync(
            () => AddAsync(stages, "settings"),
            () => FailAsync(stages, "recorder", "stop failed"),
            () => AddAsync(stages, "retire"));

        Assert.False(result.Completed);
        Assert.False(result.RecorderStopped);
        Assert.Contains("Recorder cleanup: stop failed", result.Attention);
        Assert.Equal(new[] { "settings", "recorder" }, stages);
    }

    [Fact]
    public async Task IndependentSettingsAndRecorderFailuresAreBothReported()
    {
        var stages = new List<string>();
        var flow = new NativeExitFlow();

        var result = await flow.RunAsync(
            () => FailAsync(stages, "settings", "page failed"),
            () => FailAsync(stages, "recorder", "stop failed"),
            () => AddAsync(stages, "retire"));

        Assert.False(result.Completed);
        Assert.False(result.RecorderStopped);
        Assert.Contains("Settings cleanup: page failed", result.Attention);
        Assert.Contains("Recorder cleanup: stop failed", result.Attention);
        Assert.Equal(new[] { "settings", "recorder" }, stages);
    }

    [Fact]
    public async Task RetirementFailureReturnsTerminalAttentionAfterRecorderStopped()
    {
        var stages = new List<string>();
        var flow = new NativeExitFlow();

        var result = await flow.RunAsync(
            () => AddAsync(stages, "settings"),
            () => AddAsync(stages, "recorder"),
            () => FailAsync(stages, "retire", "native cleanup failed"));

        Assert.False(result.Completed);
        Assert.True(result.RecorderStopped);
        Assert.Contains("Session cleanup: native cleanup failed", result.Attention);
        Assert.Equal(new[] { "settings", "recorder", "retire" }, stages);
    }

    [Fact]
    public async Task DuplicateExitRequestsShareOneOutcomeTaskAndNeverReplayStages()
    {
        var settingsEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSettings = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settingsCalls = 0;
        var recorderCalls = 0;
        var retireCalls = 0;
        var flow = new NativeExitFlow();
        async Task CloseSettings()
        {
            settingsCalls++;
            settingsEntered.SetResult();
            await releaseSettings.Task;
        }

        var first = flow.RunAsync(CloseSettings,
            () => { recorderCalls++; return Task.CompletedTask; },
            () => { retireCalls++; return Task.CompletedTask; });
        await settingsEntered.Task;
        var second = flow.RunAsync(
            () => throw new InvalidOperationException("must not run"),
            () => throw new InvalidOperationException("must not run"),
            () => throw new InvalidOperationException("must not run"));
        Assert.Same(first, second);

        releaseSettings.SetResult();
        var result = await first;
        var third = flow.RunAsync(
            () => throw new InvalidOperationException("must not run"),
            () => throw new InvalidOperationException("must not run"),
            () => throw new InvalidOperationException("must not run"));

        Assert.Same(first, third);
        Assert.True(result.Completed);
        Assert.Equal(1, settingsCalls);
        Assert.Equal(1, recorderCalls);
        Assert.Equal(1, retireCalls);
    }

    [Fact]
    public async Task SynchronousRecorderFailureStillStopsShortcutAdmission()
    {
        var shortcutStops = 0;

        var error = await Assert.ThrowsAsync<AggregateException>(() => NativeExitFlow.StopInputsAsync(
            () => throw new InvalidOperationException("recorder acquisition failed"),
            () => shortcutStops++));

        Assert.Equal(1, shortcutStops);
        Assert.Contains(error.InnerExceptions,
            failure => failure.Message == "recorder acquisition failed");
    }

    [Fact]
    public async Task ShortcutFailureStillAwaitsPendingRecorderSettlement()
    {
        var recorderSettlement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = NativeExitFlow.StopInputsAsync(
            () => recorderSettlement.Task,
            () => throw new InvalidOperationException("shortcut stop failed"));

        Assert.False(stop.IsCompleted);
        recorderSettlement.SetResult();
        var error = await Assert.ThrowsAsync<AggregateException>(
            () => stop.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains(error.InnerExceptions,
            failure => failure.Message == "shortcut stop failed");
    }

    [Fact]
    public async Task AsynchronousRecorderAndShortcutFailuresAreBothPreserved()
    {
        var recorderSettlement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = NativeExitFlow.StopInputsAsync(
            () => recorderSettlement.Task,
            () => throw new InvalidOperationException("shortcut stop failed"));
        recorderSettlement.SetException(new InvalidOperationException("recorder stop failed"));

        var error = await Assert.ThrowsAsync<AggregateException>(
            () => stop.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Collection(error.InnerExceptions,
            failure => Assert.Equal("shortcut stop failed", failure.Message),
            failure => Assert.Equal("recorder stop failed", failure.Message));
    }

    [Fact]
    public async Task SuccessfulInputStopAcquiresRecorderBeforeStoppingShortcuts()
    {
        var stages = new List<string>();

        await NativeExitFlow.StopInputsAsync(
            () => AddAsync(stages, "recorder"),
            () => stages.Add("shortcuts"));

        Assert.Equal(new[] { "recorder", "shortcuts" }, stages);
    }

    private static Task AddAsync(List<string> stages, string stage)
    {
        stages.Add(stage);
        return Task.CompletedTask;
    }

    private static Task FailAsync(List<string> stages, string stage, string message)
    {
        stages.Add(stage);
        return Task.FromException(new InvalidOperationException(message));
    }
}
