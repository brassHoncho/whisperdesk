namespace WhisperDesk.Core;

/// <summary>Windows CLI adapter over the reusable kill-on-close process lifetime.</summary>
internal static class WindowsJobProcessRunner
{
    public static async Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken,
        IWindowsOwnedProcessNative? native = null, IOwnedProcessResourceQuery? resourceQuery = null, TimeProvider? time = null)
    {
        var owned = WindowsOwnedProcess.Create(request, null, OwnedProcessOutputMode.CaptureDiagnostics,
            native ?? WindowsOwnedProcessNative.Instance, time ?? TimeProvider.System, resourceQuery);
        try
        {
            var start = await owned.StartAsync(cancellationToken).ConfigureAwait(false);
            if (start.Status != OwnedProcessStartStatus.Started)
            {
                owned.RequestStop();
                await owned.RetirementConfirmed.ConfigureAwait(false);
                if (start.Status == OwnedProcessStartStatus.Cancelled) throw new OperationCanceledException(cancellationToken);
                throw new TranscriptionException(TranscriptionErrorCode.RuntimeMissing, "The local transcription runtime could not be started.");
            }
            return await owned.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { await owned.StopAsync().ConfigureAwait(false); } catch { }
            throw;
        }
        finally
        {
            try { await owned.DisposeAsync().ConfigureAwait(false); }
            catch when (owned.Completion.IsFaulted) { }
            if (request.ResourceCapture is { } capture) owned.EndResourceSession(capture);
        }
    }
}
