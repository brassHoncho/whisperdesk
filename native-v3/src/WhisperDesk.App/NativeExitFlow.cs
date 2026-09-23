namespace WhisperDesk_App;

internal sealed record NativeExitResult(bool Completed, bool RecorderStopped, string? Attention);

/// <summary>UI-thread request ownership, separate from irreversible shutdown ownership.</summary>
internal sealed class NativeExitRequest
{
    private Task? _request;

    internal Task RunAsync(Func<Task<bool>> confirm, Func<Task> exit)
    {
        if (_request is not null) return _request;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _request = completion.Task;
        _ = CompleteAsync(confirm, exit, completion);
        return completion.Task;
    }

    private async Task CompleteAsync(Func<Task<bool>> confirm, Func<Task> exit, TaskCompletionSource completion)
    {
        try
        {
            if (await confirm()) await exit();
            _request = null;
            completion.TrySetResult();
        }
        catch (Exception error)
        {
            _request = null;
            completion.TrySetException(error);
        }
    }
}

/// <summary>One observed shutdown outcome; failed cleanup is never replayed as a fake retry.</summary>
internal sealed class NativeExitFlow
{
    private readonly object _gate = new();
    private Task<NativeExitResult>? _completion;

    internal Task<NativeExitResult> RunAsync(Func<Task> closeSettings, Func<Task> stopRecorder, Func<Task> retire)
    {
        lock (_gate) return _completion ??= RunCoreAsync(closeSettings, stopRecorder, retire);
    }

    internal static async Task StopInputsAsync(Func<Task> stopRecorder, Action stopShortcuts)
    {
        Task? recorderStop = null;
        var failures = new List<Exception>();
        try { recorderStop = stopRecorder(); }
        catch (Exception error) { failures.Add(error); }
        // Even synchronous recorder faults must not skip stopping input admission.
        try { stopShortcuts(); }
        catch (Exception error) { failures.Add(error); }
        if (recorderStop is not null)
        {
            try { await recorderStop; }
            catch (Exception error) { failures.Add(error); }
        }
        if (failures.Count != 0) throw new AggregateException(failures);
    }

    private static async Task<NativeExitResult> RunCoreAsync(Func<Task> closeSettings, Func<Task> stopRecorder, Func<Task> retire)
    {
        var failures = new List<string>();
        var pageSettled = false;
        var recorderStopped = false;
        try { await closeSettings(); pageSettled = true; }
        catch (Exception error) { failures.Add("Settings cleanup: " + error.Message); }
        // A failed page save or cancellation must not skip independent microphone
        // shutdown. Full retirement still requires its input observers to settle.
        try { await stopRecorder(); recorderStopped = true; }
        catch (Exception error) { failures.Add("Recorder cleanup: " + error.Message); }
        if (pageSettled && recorderStopped)
        {
            try { await retire(); }
            catch (Exception error) { failures.Add("Session cleanup: " + error.Message); }
        }
        return new(failures.Count == 0, recorderStopped,
            failures.Count == 0 ? null : string.Join(Environment.NewLine, failures));
    }
}
