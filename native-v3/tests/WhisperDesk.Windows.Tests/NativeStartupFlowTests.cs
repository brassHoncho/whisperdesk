using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class NativeStartupFlowTests
{
    [Fact]
    public async Task SuccessfulStartupIsMemoizedAndInitializerRunsOnce()
    {
        var calls = 0;
        var expected = new NativeStartupResult(true, false);
        var flow = new NativeStartupFlow(() =>
        {
            calls++;
            return Task.FromResult(expected);
        });

        var first = flow.RunAsync();
        var second = flow.RunAsync();

        Assert.Same(first, second);
        Assert.Same(expected, await first);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task InFlightStartupSharesTaskAcrossRepeatedRequests()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<NativeStartupResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var flow = new NativeStartupFlow(() =>
        {
            calls++;
            entered.SetResult();
            return release.Task;
        });

        var first = flow.RunAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = flow.RunAsync();
        var third = flow.RunAsync();

        Assert.Same(first, second);
        Assert.Same(first, third);
        Assert.False(first.IsCompleted);
        Assert.Equal(1, calls);
        release.SetResult(new(true, false));
        Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(5))).Succeeded);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FaultedStartupIsMemoizedForSynchronousAndAsynchronousFailures(bool synchronous)
    {
        var calls = 0;
        var flow = new NativeStartupFlow(() =>
        {
            calls++;
            if (synchronous) throw new InvalidOperationException("synchronous startup failure");
            return Task.FromException<NativeStartupResult>(
                new InvalidOperationException("asynchronous startup failure"));
        });

        var first = flow.RunAsync();
        var second = flow.RunAsync();

        Assert.Same(first, second);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        Assert.Contains("startup failure", error.Message);
        Assert.Same(first, flow.RunAsync());
        Assert.Equal(1, calls);
    }

    [Theory]
    [MemberData(nameof(VisibilityCases))]
    public void StartupResultProjectsSettingsVisibilityFromPrimitiveState(
        bool succeeded, bool needsSetup, string? attention, bool closing,
        bool trayAvailable, bool engineeringPreview, bool expected)
    {
        var result = new NativeStartupResult(succeeded, needsSetup, attention);

        Assert.Equal(expected, result.ShouldShowSettings(closing, trayAvailable, engineeringPreview));
    }

    public static TheoryData<bool, bool, string?, bool, bool, bool, bool> VisibilityCases => new()
    {
        // Ordinary ready startup stays quiet.
        { true, false, null, false, true, false, false },
        { false, false, null, false, true, false, true },
        { true, true, null, false, true, false, true },
        { true, false, "Review startup attention.", false, true, false, true },
        { true, false, null, false, false, false, true },
        { true, false, null, false, true, true, true },
        // Closing suppresses every reason that would otherwise reveal Settings.
        { false, true, "Attention", true, false, true, false },
    };
}
