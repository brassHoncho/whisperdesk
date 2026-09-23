using System.Runtime.ExceptionServices;
using WhisperDesk.Windows;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class ResidentRedirectWaitTests
{
    [Fact]
    public void SuccessfulRedirectSettlesOnStaWaiter()
    {
        RunSta(() =>
        {
            var calls = 0;
            ResidentRedirectWait.Run(() =>
            {
                Interlocked.Increment(ref calls);
                return Task.CompletedTask;
            }, 1_000);
            Assert.Equal(1, calls);
        });
    }

    [Fact]
    public void RedirectExceptionIsObservedByOriginalStaCaller()
    {
        RunSta(() =>
        {
            var expected = new InvalidOperationException("redirect failed");
            var actual = Assert.Throws<InvalidOperationException>(() =>
                ResidentRedirectWait.Run(() => Task.FromException(expected), 1_000));
            Assert.Same(expected, actual);
        });
    }

    [Fact]
    public void TimeoutReturnsBeforeLateFaultingWorkerAndLateWorkerSettlesSafely()
    {
        using var release = new ManualResetEventSlim();
        using var settled = new ManualResetEventSlim();
        RunSta(() =>
        {
            try
            {
                var timeout = Assert.Throws<TimeoutException>(() => ResidentRedirectWait.Run(async () =>
                {
                    try
                    {
                        while (!release.IsSet) await Task.Delay(10);
                        throw new InvalidOperationException("late redirect failure");
                    }
                    finally { settled.Set(); }
                }, 100));
                Assert.Contains("100 milliseconds", timeout.Message);
            }
            finally
            {
                // Always release the worker, including when an assertion above fails.
                release.Set();
            }
            Assert.True(settled.Wait(TimeSpan.FromSeconds(3)));
        });
    }

    [Fact]
    public void InvalidDelegateAndTimeoutAreRejectedBeforeNativeWait()
    {
        RunSta(() =>
        {
            Assert.Throws<ArgumentNullException>(() => ResidentRedirectWait.Run(null!));
            Assert.Throws<ArgumentOutOfRangeException>(() => ResidentRedirectWait.Run(
                () => Task.CompletedTask, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => ResidentRedirectWait.Run(
                () => Task.CompletedTask, 10_001));
        });
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = error; }
        })
        {
            // A harness failure cannot strand a foreground thread in the test host.
            IsBackground = true,
            Name = "ResidentRedirectWaitTests.STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(5)))
            throw new TimeoutException("The redirect waiter test STA did not settle within five seconds.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
