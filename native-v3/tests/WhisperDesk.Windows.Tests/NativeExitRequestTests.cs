using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class NativeExitRequestTests
{
    [Fact]
    public async Task ConcurrentRequestsShareOneConfirmationAndExit()
    {
        var request = new NativeExitRequest();
        var confirmationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConfirmation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmations = 0;
        var exits = 0;
        async Task<bool> Confirm()
        {
            confirmations++;
            confirmationEntered.TrySetResult();
            await releaseConfirmation.Task;
            return true;
        }

        var first = request.RunAsync(Confirm, () => { exits++; return Task.CompletedTask; });
        await confirmationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = request.RunAsync(
            () => throw new InvalidOperationException("duplicate confirmation ran"),
            () => throw new InvalidOperationException("duplicate exit ran"));
        Assert.Same(first, second);

        releaseConfirmation.TrySetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, confirmations);
        Assert.Equal(1, exits);
    }

    [Fact]
    public async Task KeepChoiceSkipsExitAndAllowsLaterRequest()
    {
        var request = new NativeExitRequest();
        var confirmations = 0;
        var exits = 0;

        await request.RunAsync(
            () => { confirmations++; return Task.FromResult(false); },
            () => { exits++; return Task.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(5));
        await request.RunAsync(
            () => { confirmations++; return Task.FromResult(true); },
            () => { exits++; return Task.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, confirmations);
        Assert.Equal(1, exits);
    }

    [Fact]
    public async Task ConfirmationFailurePropagatesAndAllowsRetry()
    {
        var request = new NativeExitRequest();
        var confirmations = 0;
        var exits = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => request.RunAsync(
            () =>
            {
                confirmations++;
                return Task.FromException<bool>(new InvalidOperationException("confirmation failed"));
            },
            () => { exits++; return Task.CompletedTask; }));

        await request.RunAsync(
            () => { confirmations++; return Task.FromResult(true); },
            () => { exits++; return Task.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, confirmations);
        Assert.Equal(1, exits);
    }
}
