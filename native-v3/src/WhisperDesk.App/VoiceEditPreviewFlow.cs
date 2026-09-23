#if DEBUG || WHISPERDESK_VOICE_EDIT_ENGINEERING_PREVIEW
using WhisperDesk.Core;

namespace WhisperDesk_App;

internal sealed record VoiceEditPreviewIdentity(
    Guid SessionId,
    Guid AttemptId,
    long Revision,
    long PresentationGeneration);

internal sealed record VoiceEditPreviewDisplay(
    VoiceEditPreviewIdentity Identity,
    string Candidate);

internal sealed record VoiceEditPreviewGeneration(
    long PresentationGeneration,
    Task<VoiceEditPreviewGenerateOutcome> Completion);

internal sealed partial class VoiceEditPreviewFlow
{
    private readonly object _gate = new();
    private readonly VoiceEditPreviewSession _session;
    private readonly IAsyncDisposable _composition;
    private Task<VoiceEditPreviewGenerateOutcome>? _generationTask;
    private Task? _closeTask;
    private VoiceEditPreviewDisplay? _display;
    private long _presentationGeneration;
    private bool _closed;

    internal VoiceEditPreviewFlow(
        ILocalEditProvider provider,
        LocalEditModelSpec model,
        IAsyncDisposable composition,
        Func<Task<IVoiceEditPreviewTarget>>? targetFactory = null)
    {
        _session = new VoiceEditPreviewSession(
            provider ?? throw new ArgumentNullException(nameof(provider)),
            model ?? throw new ArgumentNullException(nameof(model)));
        _composition = composition ?? throw new ArgumentNullException(nameof(composition));
        _targetFactory = targetFactory;
    }

    internal VoiceEditPreviewSnapshot Snapshot => _session.Snapshot;

    internal bool IsGenerationPending
    {
        get { lock (_gate) return _generationTask is not null; }
    }

    internal bool CanGenerate(string? source, string? instruction)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrWhiteSpace(instruction)) return false;
        lock (_gate) return !_closed && _generationTask is null && _targetTask is null &&
            (_targetFactory is null || (_target?.IsAvailable == true && _selection?.Text == source));
    }

    internal bool TryGetDisplay(out VoiceEditPreviewDisplay display)
    {
        lock (_gate)
        {
            if (!_closed && _generationTask is null && _display is not null)
            {
                display = _display;
                return true;
            }
        }

        display = null!;
        return false;
    }

    internal bool TryGetDisplay(
        VoiceEditPreviewGeneration generation,
        out VoiceEditPreviewDisplay display)
    {
        ArgumentNullException.ThrowIfNull(generation);
        lock (_gate)
        {
            if (!_closed && _generationTask is null && _display is not null &&
                generation.PresentationGeneration == _presentationGeneration &&
                _display.Identity.PresentationGeneration == generation.PresentationGeneration)
            {
                display = _display;
                return true;
            }
        }

        display = null!;
        return false;
    }

    internal Task<VoiceEditPreviewGenerateOutcome> GenerateAsync(string? source, string? instruction)
    {
        BeginGeneration(source, instruction, out var generation);
        return generation.Completion;
    }

    internal bool TryBeginGeneration(
        string? source,
        string? instruction,
        out VoiceEditPreviewGeneration generation) =>
        BeginGeneration(source, instruction, out generation);

    internal bool IsCurrent(VoiceEditPreviewGeneration generation)
    {
        ArgumentNullException.ThrowIfNull(generation);
        lock (_gate)
            return !_closed && generation.PresentationGeneration == _presentationGeneration;
    }

    private bool BeginGeneration(
        string? source,
        string? instruction,
        out VoiceEditPreviewGeneration generation)
    {
        TaskCompletionSource<VoiceEditPreviewGenerateOutcome> completion;
        long presentationGeneration;
        lock (_gate)
        {
            if (_closed)
            {
                generation = new VoiceEditPreviewGeneration(
                    _presentationGeneration,
                    Task.FromResult(VoiceEditPreviewGenerateOutcome.RejectedClosed));
                return false;
            }
            if (_generationTask is not null)
            {
                generation = new VoiceEditPreviewGeneration(
                    _presentationGeneration,
                    Task.FromResult(VoiceEditPreviewGenerateOutcome.RejectedBusy));
                return false;
            }
            if (_targetTask is not null || (_targetFactory is not null &&
                (_target?.IsAvailable != true || _selection is null || _selection.Text != source)))
            {
                generation = new VoiceEditPreviewGeneration(_presentationGeneration,
                    Task.FromResult(VoiceEditPreviewGenerateOutcome.RejectedBusy));
                return false;
            }

            _display = null;
            presentationGeneration = checked(++_presentationGeneration);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _generationTask = completion.Task;
        }

        generation = new VoiceEditPreviewGeneration(presentationGeneration, completion.Task);

        Task<VoiceEditPreviewGenerateOutcome> sessionGeneration;
        try { sessionGeneration = _session.GenerateAsync(source, instruction); }
        catch { sessionGeneration = Task.FromResult(VoiceEditPreviewGenerateOutcome.Failed); }
        _ = CompleteGenerationAsync(sessionGeneration, completion, presentationGeneration);
        return true;
    }

    internal void InvalidateInput() => RevokeCurrent();

    internal void Cancel()
    {
        RevokeCurrent();
        _ = RevokeTargetAsync();
    }

    internal bool TryCopy(VoiceEditPreviewIdentity identity, Action<string> sink)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(sink);
        string candidate;
        lock (_gate)
        {
            if (_closed || _generationTask is not null || _display is null || _display.Identity != identity)
                return false;
            candidate = _display.Candidate;
        }

        sink(candidate);
        return true;
    }

    internal Task CloseAsync()
    {
        TaskCompletionSource? completion = null;
        Task result;
        Task<VoiceEditPreviewGenerateOutcome>? generation;
        lock (_gate)
        {
            if (_closeTask is not null) return _closeTask;
            _closed = true;
            _display = null;
            _presentationGeneration = checked(_presentationGeneration + 1);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _closeTask = completion.Task;
            result = _closeTask;
            generation = _generationTask;
        }

        Task sessionClose;
        Task compositionDispose;
        try { sessionClose = _session.CloseAsync(); }
        catch (Exception error) { sessionClose = Task.FromException(error); }
        try { compositionDispose = _composition.DisposeAsync().AsTask(); }
        catch (Exception error) { compositionDispose = Task.FromException(error); }
        _ = CompleteCloseAsync(completion, sessionClose, Task.WhenAll(compositionDispose, CloseTargetAsync()), generation);
        return result;
    }

    private async Task CompleteGenerationAsync(
        Task<VoiceEditPreviewGenerateOutcome> generation,
        TaskCompletionSource<VoiceEditPreviewGenerateOutcome> completion,
        long presentationGeneration)
    {
        VoiceEditPreviewGenerateOutcome outcome;
        try { outcome = await generation.ConfigureAwait(false); }
        catch { outcome = VoiceEditPreviewGenerateOutcome.Failed; }

        var snapshot = _session.Snapshot;
        lock (_gate)
        {
            if (ReferenceEquals(_generationTask, completion.Task))
            {
                if (!_closed && _presentationGeneration == presentationGeneration &&
                    outcome == VoiceEditPreviewGenerateOutcome.PreviewReady &&
                    snapshot is { State: VoiceEditPreviewState.PreviewReady, AttemptId: not null, Candidate: not null })
                {
                    _display = new VoiceEditPreviewDisplay(
                        new VoiceEditPreviewIdentity(snapshot.SessionId, snapshot.AttemptId.Value,
                            snapshot.Revision, presentationGeneration),
                        snapshot.Candidate);
                }
                _generationTask = null;
            }
        }

        completion.TrySetResult(outcome);
    }

    private void RevokeCurrent()
    {
        lock (_gate)
        {
            if (_closed) return;
            _display = null;
            _presentationGeneration = checked(_presentationGeneration + 1);
        }
        _session.Invalidate();
    }

    private static async Task CompleteCloseAsync(
        TaskCompletionSource completion,
        Task sessionClose,
        Task compositionDispose,
        Task<VoiceEditPreviewGenerateOutcome>? generation)
    {
        try
        {
            if (generation is null)
                await Task.WhenAll(sessionClose, compositionDispose).ConfigureAwait(false);
            else
                await Task.WhenAll(sessionClose, compositionDispose, generation).ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (OperationCanceledException error)
        {
            completion.TrySetCanceled(error.CancellationToken);
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }
    }
}

internal sealed class VoiceEditPreviewAdmission
{
    private readonly SemaphoreSlim _recorderGate;
    private readonly Func<bool> _reciprocalConditionsAvailable;

    internal VoiceEditPreviewAdmission(
        SemaphoreSlim recorderGate,
        Func<bool> reciprocalConditionsAvailable)
    {
        _recorderGate = recorderGate ?? throw new ArgumentNullException(nameof(recorderGate));
        _reciprocalConditionsAvailable = reciprocalConditionsAvailable ??
            throw new ArgumentNullException(nameof(reciprocalConditionsAvailable));
    }

    internal bool IsAvailableBeforeAcquire() =>
        _recorderGate.CurrentCount != 0 && _reciprocalConditionsAvailable();

    internal bool IsAvailableWhileReserved() => _reciprocalConditionsAvailable();
}

internal sealed class VoiceEditPreviewReservation
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _recorderGate;
    private IDisposable? _lifetimeLease;
    private Task<VoiceEditPreviewFlow>? _setupTask;
    private Task _showTask = Task.CompletedTask;
    private Task? _closeTask;
    private VoiceEditPreviewFlow? _flow;
    private bool _closed;
    private bool _showStarted;
    private bool _successfullyReleased;

    private VoiceEditPreviewReservation(SemaphoreSlim recorderGate, IDisposable lifetimeLease)
    {
        _recorderGate = recorderGate;
        _lifetimeLease = lifetimeLease;
    }

    internal bool SuccessfullyReleased
    {
        get { lock (_gate) return _successfullyReleased; }
    }

    internal TerminalOperations Operations { get; } = new();

    internal VoiceEditPreviewFlow? Flow
    {
        get { lock (_gate) return _flow; }
    }

    internal static bool TryAcquire(
        SemaphoreSlim recorderGate,
        TerminalOperations lifetime,
        bool rightCtrlInitializationPending,
        VoiceEditPreviewAdmission admission,
        out VoiceEditPreviewReservation reservation)
    {
        ArgumentNullException.ThrowIfNull(recorderGate);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(admission);
        reservation = null!;

        var lease = lifetime.Enter();
        if (lease is null) return false;
        if (rightCtrlInitializationPending || !CheckAdmission(admission.IsAvailableBeforeAcquire))
        {
            lease.Dispose();
            return false;
        }
        if (!recorderGate.Wait(0))
        {
            lease.Dispose();
            return false;
        }
        if (rightCtrlInitializationPending || !CheckAdmission(admission.IsAvailableWhileReserved))
        {
            recorderGate.Release();
            lease.Dispose();
            return false;
        }

        reservation = new VoiceEditPreviewReservation(recorderGate, lease);
        return true;
    }

    private static bool CheckAdmission(Func<bool> admissionAvailable)
    {
        try { return admissionAvailable(); }
        catch { return false; }
    }

    internal Task<VoiceEditPreviewFlow> StartSetup(Func<Task<VoiceEditPreviewFlow>> setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        TaskCompletionSource<VoiceEditPreviewFlow> completion;
        lock (_gate)
        {
            if (_setupTask is not null) return _setupTask;
            if (_closed) return Task.FromException<VoiceEditPreviewFlow>(
                new InvalidOperationException("The local edit preview reservation is closing."));
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _setupTask = completion.Task;
        }

        Task<VoiceEditPreviewFlow> produced;
        try
        {
            produced = setup() ?? Task.FromException<VoiceEditPreviewFlow>(
                new InvalidOperationException("The local edit preview setup did not return a task."));
        }
        catch (Exception error)
        {
            produced = Task.FromException<VoiceEditPreviewFlow>(error);
        }
        _ = CompleteSetupAsync(produced, completion);
        return completion.Task;
    }

    internal Task StartShow(Func<Task> show)
    {
        ArgumentNullException.ThrowIfNull(show);
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_showStarted || _closed)
                return Task.FromException(new InvalidOperationException(
                    "The local edit preview is already showing or closing."));
            _showStarted = true;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _showTask = completion.Task;
        }

        Task shown;
        try
        {
            shown = show() ?? Task.FromException(
                new InvalidOperationException("The local edit preview show operation did not return a task."));
        }
        catch (Exception error)
        {
            shown = Task.FromException(error);
        }
        _ = CompleteShowAsync(shown, completion);
        return completion.Task;
    }

    internal Task CloseAsync()
    {
        TaskCompletionSource? completion = null;
        Task result;
        lock (_gate)
        {
            if (_closeTask is not null) return _closeTask;
            _closed = true;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _closeTask = completion.Task;
            result = _closeTask;
        }

        var operationsDrain = Operations.CloseAsync();
        _ = CompleteCloseAsync(completion, operationsDrain);
        return result;
    }

    private async Task CompleteSetupAsync(
        Task<VoiceEditPreviewFlow> produced,
        TaskCompletionSource<VoiceEditPreviewFlow> completion)
    {
        try
        {
            var flow = await produced.ConfigureAwait(false) ??
                throw new InvalidOperationException("The local edit preview setup returned no flow.");
            lock (_gate) _flow = flow;
            completion.TrySetResult(flow);
        }
        catch (OperationCanceledException error)
        {
            completion.TrySetCanceled(error.CancellationToken);
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }
    }

    private static async Task CompleteShowAsync(Task shown, TaskCompletionSource completion)
    {
        try
        {
            await shown.ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (OperationCanceledException error)
        {
            completion.TrySetCanceled(error.CancellationToken);
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }
    }

    private async Task CompleteCloseAsync(TaskCompletionSource completion, Task operationsDrain)
    {
        VoiceEditPreviewFlow? flow = null;
        Task setup;
        Task show;
        lock (_gate)
        {
            setup = _setupTask ?? Task.CompletedTask;
            show = _showTask;
            flow = _flow;
        }

        if (flow is null)
        {
            try { await setup.ConfigureAwait(false); }
            catch { }
            lock (_gate) flow = _flow;
        }

        Task flowClose;
        try { flowClose = flow?.CloseAsync() ?? Task.CompletedTask; }
        catch (Exception error) { flowClose = Task.FromException(error); }

        Exception? failure = null;
        try { await flowClose.ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        try { await show.ConfigureAwait(false); }
        catch { }
        await operationsDrain.ConfigureAwait(false);

        IDisposable? lifetimeLease;
        lock (_gate)
        {
            lifetimeLease = _lifetimeLease;
            _lifetimeLease = null;
            if (failure is null)
            {
                _recorderGate.Release();
                _successfullyReleased = true;
            }
        }
        lifetimeLease?.Dispose();

        if (failure is OperationCanceledException cancelled)
            completion.TrySetCanceled(cancelled.CancellationToken);
        else if (failure is not null)
            completion.TrySetException(failure);
        else
            completion.TrySetResult();
    }
}
#endif
