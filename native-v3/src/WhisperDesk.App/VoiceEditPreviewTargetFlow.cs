#if DEBUG || WHISPERDESK_VOICE_EDIT_ENGINEERING_PREVIEW
using WhisperDesk.Core;

namespace WhisperDesk_App;

internal interface IVoiceEditPreviewTarget : IAsyncDisposable
{
    bool IsAvailable { get; }
    Task Exited { get; }
    Task<VoiceEditCaptureResult> CaptureAsync();
    Task<VoiceEditApplyResult> ApplyAsync(VoiceEditSelection selection, string candidate);
    Task<VoiceEditTargetOutcome> UndoAsync(VoiceEditUndo undo);
    Task<VoiceEditTargetOutcome> RevokeAsync();
}

internal sealed class VoiceEditPreviewTarget(VoiceEditTargetArtifacts artifacts, VoiceEditTargetClient client) : IVoiceEditPreviewTarget
{
    public bool IsAvailable => client.IsAvailable;
    public Task Exited => client.Exited;
    public Task<VoiceEditCaptureResult> CaptureAsync() => client.CaptureAsync();
    public Task<VoiceEditApplyResult> ApplyAsync(VoiceEditSelection selection, string candidate) => client.ApplyAsync(selection, candidate);
    public Task<VoiceEditTargetOutcome> UndoAsync(VoiceEditUndo undo) => client.UndoAsync(undo);
    public Task<VoiceEditTargetOutcome> RevokeAsync() => client.RevokeAsync();
    public async ValueTask DisposeAsync()
    {
        try { await client.DisposeAsync().ConfigureAwait(false); }
        finally { artifacts.Dispose(); }
    }
}

internal sealed partial class VoiceEditPreviewFlow
{
    private readonly Func<Task<IVoiceEditPreviewTarget>>? _targetFactory;
    private IVoiceEditPreviewTarget? _target;
    private Task<VoiceEditTargetOutcome>? _targetTask;
    private VoiceEditSelection? _selection;
    private VoiceEditUndo? _undo;
    private VoiceEditTargetOutcome? _lastTargetOutcome;
    private bool _targetFaulted;

    internal bool HasTargetCapability => _targetFactory is not null;
    internal bool IsTargetPending { get { lock (_gate) return _targetTask is not null; } }
    internal Task TargetOperationCompletion { get { lock (_gate) return _targetTask ?? (Task)Task.CompletedTask; } }
    internal bool CanStartTarget { get { lock (_gate) return !_closed && _targetFactory is not null && _target is null && _targetTask is null; } }
    internal bool CanCaptureSelection { get { lock (_gate) return TargetReady() && _generationTask is null; } }
    internal bool CanUndo { get { lock (_gate) return TargetReady() && _undo is not null && _generationTask is null; } }
    internal string? SelectedSource { get { lock (_gate) return _selection?.Text; } }
    internal Task TargetExited { get { lock (_gate) return _target?.Exited ?? Task.CompletedTask; } }
    internal VoiceEditTargetOutcome? LastTargetOutcome { get { lock (_gate) return _lastTargetOutcome; } }
    internal bool CanApply(VoiceEditPreviewIdentity? identity)
    {
        lock (_gate) return TargetReady() && _generationTask is null && _selection is not null &&
            identity is not null && _display?.Identity == identity;
    }
    private bool TargetReady() => !_closed && !_targetFaulted && _targetTask is null && _target?.IsAvailable == true;

    internal Task<VoiceEditTargetOutcome> StartTargetAsync() => RunTargetOperation(
        () => CanStartTarget,
        async () =>
        {
            var target = await _targetFactory!().ConfigureAwait(false);
            lock (_gate) _target = target; // Even a late startup is owned and joined by CloseTargetAsync.
            _ = ObserveTargetExitAsync(target);
            return VoiceEditTargetOutcome.Revoked;
        });

    internal Task<VoiceEditTargetOutcome> CaptureSelectionAsync()
    {
        long presentation = 0;
        return RunTargetOperation(
        () => CanCaptureSelection,
        async () =>
        {
            var result = await _target!.CaptureAsync().ConfigureAwait(false);
            lock (_gate) { if (!_closed && presentation == _presentationGeneration) _selection = result.Selection; }
            return result.Outcome;
        },
        () => { _selection = null; _undo = null; RevokeCurrent(); presentation = _presentationGeneration; });
    }

    internal Task<VoiceEditTargetOutcome> ApplyAsync(VoiceEditPreviewIdentity identity)
    {
        VoiceEditSelection? selection = null;
        string? candidate = null;
        return RunTargetOperation(() => CanApply(identity), async () =>
        {
            var result = await _target!.ApplyAsync(selection!, candidate!).ConfigureAwait(false);
            lock (_gate) { if (!_closed) _undo = result.Undo; }
            return result.Outcome;
        }, () => { selection = _selection; candidate = _display!.Candidate; _selection = null; _undo = null; }, mutation: true);
    }

    internal Task<VoiceEditTargetOutcome> UndoAsync()
    {
        VoiceEditUndo? undo = null;
        return RunTargetOperation(() => CanUndo, () => _target!.UndoAsync(undo!),
            () => { undo = _undo; _undo = null; _selection = null; }, mutation: true);
    }

    private Task<VoiceEditTargetOutcome> RevokeTargetAsync() => RunTargetOperation(
        () => TargetReady(), () => _target!.RevokeAsync(), () => { _selection = null; _undo = null; });

    private Task<VoiceEditTargetOutcome> RunTargetOperation(
        Func<bool> allowed, Func<Task<VoiceEditTargetOutcome>> run, Action? claim = null, bool mutation = false)
    {
        TaskCompletionSource<VoiceEditTargetOutcome> completion;
        lock (_gate)
        {
            if (!allowed()) return Task.FromResult(VoiceEditTargetOutcome.Stale);
            claim?.Invoke();
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _targetTask = completion.Task;
        }
        _ = CompleteTargetOperationAsync(run, completion, mutation);
        return completion.Task;
    }

    private async Task CompleteTargetOperationAsync(Func<Task<VoiceEditTargetOutcome>> run,
        TaskCompletionSource<VoiceEditTargetOutcome> completion, bool mutation)
    {
        VoiceEditTargetOutcome outcome;
        try { outcome = await run().ConfigureAwait(false); }
        catch { outcome = mutation ? VoiceEditTargetOutcome.OutcomeUnknown : VoiceEditTargetOutcome.Unavailable; }
        lock (_gate)
        {
            // A completed mutation remains Applied/Undone/Unknown even if close invalidated its presentation.
            _lastTargetOutcome = outcome;
            if (outcome == VoiceEditTargetOutcome.OutcomeUnknown) _targetFaulted = true;
            _targetTask = null;
            if (_closed || _target?.IsAvailable != true || outcome == VoiceEditTargetOutcome.OutcomeUnknown)
            { _selection = null; _undo = null; }
        }
        completion.TrySetResult(outcome);
    }

    private async Task ObserveTargetExitAsync(IVoiceEditPreviewTarget target)
    {
        try { await target.Exited.ConfigureAwait(false); }
        catch { }
        lock (_gate) { if (ReferenceEquals(_target, target)) { _selection = null; _undo = null; } }
    }

    private async Task CloseTargetAsync()
    {
        Task? pending;
        lock (_gate) { pending = _targetTask; _selection = null; _undo = null; }
        if (pending is not null) await pending.ConfigureAwait(false);
        IVoiceEditPreviewTarget? target;
        lock (_gate) target = _target;
        if (target is not null) await target.DisposeAsync().ConfigureAwait(false);
    }
}
#endif
