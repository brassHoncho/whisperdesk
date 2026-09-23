namespace WhisperDesk.Core;

internal interface INativeSpeechHostConnection : IAsyncDisposable
{
    Task<SpeechWire> ConnectAsync(CancellationToken cancellationToken);
    bool IsRunning { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken);
    void BeginResourceSession(ResourceSessionCapture capture) { }
    void SampleResources(ResourceSessionCapture capture, ResourceBoundary boundary) { }
    void EndResourceSession(ResourceSessionCapture capture) { }
}

/// <summary>Owns the authenticated pipe and process job; protocol stays with the provider.</summary>
internal sealed class NativeSpeechHostConnection(NativeHostSettings settings) : INativeSpeechHostConnection
{
    private WindowsOwnedProcess? _process;
    private PrivateSpeechPipe? _pipe;
    private ResourceSessionCapture? _capture;
    public void BeginResourceSession(ResourceSessionCapture capture) { _capture = capture; _process?.BeginResourceSession(capture); }
    public void SampleResources(ResourceSessionCapture capture, ResourceBoundary boundary) => capture.Capture(boundary, _process);
    public void EndResourceSession(ResourceSessionCapture capture)
    {
        _process?.EndResourceSession(capture);
        if (ReferenceEquals(_capture, capture)) _capture = null;
    }
    public bool IsRunning => _process is not null && !_process.Completion.IsCompleted;

    public async Task<SpeechWire> ConnectAsync(CancellationToken cancellationToken)
    {
        _pipe = PrivateSpeechPipe.Create();
        var connected = _pipe.Stream.WaitForConnectionAsync(cancellationToken);
        _process = WindowsOwnedProcess.Create(new(settings.ExecutablePath,
            [_pipe.Name, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), settings.RuntimeDirectory, settings.RuntimeArchive]) { ResourceCapture = _capture });
        var start = await _process.StartAsync(cancellationToken).ConfigureAwait(false);
        if (start.Status != OwnedProcessStartStatus.Started)
        {
            _process.RequestStop();
            await _process.RetirementConfirmed.ConfigureAwait(false);
            if (start.Status == OwnedProcessStartStatus.Cancelled) throw new OperationCanceledException(cancellationToken);
            throw new TranscriptionException(TranscriptionErrorCode.RuntimeMissing, "The local transcription runtime could not be started.");
        }
        await connected.ConfigureAwait(false);
        _pipe.Authenticate(_process.ProcessId);
        return new(_pipe.Stream);
    }

    public Task WaitForExitAsync(CancellationToken cancellationToken) => _process!.Completion.WaitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        var process = _process; _process = null;
        try { if (process is not null) await process.DisposeAsync().ConfigureAwait(false); }
        finally { _pipe?.Dispose(); _pipe = null; }
    }
}
