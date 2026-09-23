namespace WhisperDesk.Core;

public readonly record struct VocabularyCommittedWrite<TSnapshot>(
    bool Refreshed,
    TSnapshot? Snapshot,
    Exception? RefreshError);

public readonly record struct VocabularyStartupSnapshot(
    VocabularyStartupResolution Resolution,
    IReadOnlyList<VocabularyEntry> Entries);

public sealed class VocabularyWriteCoordinator
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _uiDataGate;
    private readonly VocabularyEditorState _state;
    private readonly Func<bool> _isTerminal;
    private readonly Func<bool> _isDataBusy;
    private VocabularyMutationTicket? _activeTicket;
    private Task _pendingTask = Task.CompletedTask;
    private Task _transferDrainTask = Task.CompletedTask;

    public VocabularyWriteCoordinator(
        SemaphoreSlim uiDataGate,
        VocabularyEditorState state,
        Func<bool> isTerminal,
        Func<bool> isDataBusy)
    {
        _uiDataGate = uiDataGate ?? throw new ArgumentNullException(nameof(uiDataGate));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _isTerminal = isTerminal ?? throw new ArgumentNullException(nameof(isTerminal));
        _isDataBusy = isDataBusy ?? throw new ArgumentNullException(nameof(isDataBusy));
    }

    public async Task<VocabularyStartupSnapshot?> InitializeStartupAsync(
        Func<Task<IReadOnlyList<VocabularyEntry>>> loadEntriesAsync,
        Func<Task<string?>> loadSavedProfileAsync)
    {
        ArgumentNullException.ThrowIfNull(loadEntriesAsync);
        ArgumentNullException.ThrowIfNull(loadSavedProfileAsync);

        await _uiDataGate.WaitAsync();
        try
        {
            var entries = await loadEntriesAsync();
            var savedProfile = await loadSavedProfileAsync();
            if (_isTerminal()) return null;
            var resolution = VocabularyEditorState.ResolveStartup(entries, savedProfile);
            _state.ApplyStartup(resolution);
            return new(resolution, entries);
        }
        finally { _uiDataGate.Release(); }
    }

    public Task StartAsync<TSnapshot>(
        VocabularyMutationTicket ticket,
        Func<Task> commitAsync,
        Func<Task<TSnapshot>> refreshAsync,
        Action<VocabularyCommittedWrite<TSnapshot>> publishCommitted,
        Action<Exception> publishCommitFailure,
        Action publishAborted,
        Action settled)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(commitAsync);
        ArgumentNullException.ThrowIfNull(refreshAsync);
        ArgumentNullException.ThrowIfNull(publishCommitted);
        ArgumentNullException.ThrowIfNull(publishCommitFailure);
        ArgumentNullException.ThrowIfNull(publishAborted);
        ArgumentNullException.ThrowIfNull(settled);

        var start = new TaskCompletionSource();
        Task pending;
        lock (_sync)
        {
            if (_activeTicket is not null)
                throw new InvalidOperationException("A vocabulary write is already active.");
            _activeTicket = ticket;
            pending = RunAsync(start.Task, ticket, commitAsync, refreshAsync, publishCommitted, publishCommitFailure, publishAborted, settled);
            _pendingTask = pending;
        }
        start.SetResult();
        return pending;
    }

    public Task FreezeForTransfer()
    {
        lock (_sync)
        {
            var marked = _state.FreezeForTransfer();
            _transferDrainTask = marked is not null && _activeTicket?.OperationId == marked
                ? _pendingTask
                : Task.CompletedTask;
            return _transferDrainTask;
        }
    }

    public async Task DrainPendingAsync(CancellationToken cancellationToken = default)
    {
        Task drain;
        lock (_sync) drain = _transferDrainTask;
        await drain.WaitAsync(cancellationToken);
    }

    public void EndTransfer()
    {
        lock (_sync)
        {
            _state.UnfreezeAfterTransfer();
            _transferDrainTask = Task.CompletedTask;
        }
    }

    private async Task RunAsync<TSnapshot>(
        Task start,
        VocabularyMutationTicket ticket,
        Func<Task> commitAsync,
        Func<Task<TSnapshot>> refreshAsync,
        Action<VocabularyCommittedWrite<TSnapshot>> publishCommitted,
        Action<Exception> publishCommitFailure,
        Action publishAborted,
        Action settled)
    {
        var gateHeld = false;
        try
        {
            await start;
            await _uiDataGate.WaitAsync();
            gateHeld = true;
            if (!_state.CanStartStoreCall(ticket, _isTerminal(), _isDataBusy()))
            {
                if (!_isTerminal()) publishAborted();
                return;
            }

            try { await commitAsync(); }
            catch (Exception error)
            {
                if (!_isTerminal()) publishCommitFailure(error);
                return;
            }
            if (_isTerminal()) return;

            var refreshed = false;
            TSnapshot? snapshot = default;
            Exception? refreshError = null;
            try
            {
                snapshot = await refreshAsync();
                refreshed = true;
            }
            catch (Exception error) { refreshError = error; }
            if (_isTerminal()) return;
            publishCommitted(new(refreshed, snapshot, refreshError));
        }
        finally
        {
            if (gateHeld) _uiDataGate.Release();
            _state.ReleaseMutation(ticket);
            lock (_sync)
            {
                if (_activeTicket?.OperationId == ticket.OperationId) _activeTicket = null;
            }
            settled();
        }
    }
}
