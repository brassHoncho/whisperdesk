using System.Runtime.InteropServices;

namespace WhisperDesk.Windows;

public static class ResidentRedirectWait
{
    public static void Run(Func<Task> redirect, int timeoutMilliseconds = 10_000)
    {
        ArgumentNullException.ThrowIfNull(redirect);
        if (timeoutMilliseconds is < 1 or > 10_000)
            throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds), "The redirect wait must be between 1 and 10000 milliseconds.");

        // A COM-aware bounded STA wait preserves the apartment without blocking redirection.
        // The worker owns the event after a timeout, so late completion cannot signal a recycled handle.
        var signal = new EventWaitHandle(false, EventResetMode.ManualReset);
        var deadlineExpired = 0;
        var operation = Task.Run(async () =>
        {
            try { await redirect(); }
            finally
            {
                signal.Set();
                if (Interlocked.Exchange(ref deadlineExpired, 2) == 1) signal.Dispose();
            }
        });
        var result = CoWaitForMultipleObjects(0, (uint)timeoutMilliseconds, 1,
            [signal.SafeWaitHandle.DangerousGetHandle()], out _);
        if (result != 0)
        {
            if (Interlocked.Exchange(ref deadlineExpired, 1) == 2) signal.Dispose();
            // Observe a possible later fault. A timeout does not start another data owner.
            _ = operation.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new TimeoutException($"The running app did not acknowledge the launch within {timeoutMilliseconds} milliseconds.");
        }
        try { operation.GetAwaiter().GetResult(); }
        finally { signal.Dispose(); }
    }

    [DllImport("ole32.dll")]
    private static extern int CoWaitForMultipleObjects(uint flags, uint timeoutMilliseconds, uint count,
        nint[] handles, out uint index);
}
