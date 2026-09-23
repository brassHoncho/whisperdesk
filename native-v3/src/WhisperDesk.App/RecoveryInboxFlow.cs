using System.ComponentModel;
using WhisperDesk.Core;

namespace WhisperDesk_App;

[Flags]
internal enum RecoveryInboxAllowedActions
{
    None = 0,
    Retry = 1,
    Discard = 2,
    Cleanup = 4,
    RetryCpu = 8
}

internal enum RecoveryInboxAction
{
    Retry,
    Discard,
    Cleanup,
    RetryCpu
}

internal enum RecoveryInboxLoadState
{
    NotLoaded,
    Loading,
    Ready,
    Empty,
    Failed,
    Cancelled,
    Closed
}

internal sealed record RecoveryInboxItem(
    long PageGeneration,
    RecoverySummary Summary,
    RecoveryInboxAllowedActions AllowedActions) : INotifyPropertyChanged
{
    private bool _actionControlsEnabled;
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool ActionControlsEnabled
    {
        get => _actionControlsEnabled;
        private set
        {
            if (_actionControlsEnabled == value) return;
            _actionControlsEnabled = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActionControlsEnabled)));
        }
    }

    internal void SetActionControlsEnabled(bool enabled) => ActionControlsEnabled = enabled;

    public string CreatedLabel => Summary.CreatedUtc is { } created
        ? created.LocalDateTime.ToString("g")
        : "Creation time unavailable";
    public string ProviderProfileLabel => string.IsNullOrWhiteSpace(Summary.Profile)
        ? Summary.ProviderId
        : $"{Summary.ProviderId} · {Summary.Profile}";
    public string StateLabel => Summary.State switch
    {
        RecoveryState.Pending => "Ready to retry or discard",
        RecoveryState.SavedCleanupPending => "Transcript saved · audio cleanup pending",
        RecoveryState.DiscardRequested => "Discard requested · audio cleanup pending",
        _ => "Recovery details unavailable"
    };
    public override string ToString() => $"{CreatedLabel} · {ProviderProfileLabel} · {StateLabel}";
    public string AvailabilityLabel => AllowedActions == RecoveryInboxAllowedActions.None
        ? "This item cannot be changed because its local recovery details are unavailable. Refresh to check again."
        : "Stored only on this PC.";
    public string PrimaryActionLabel => AllowedActions.HasFlag(RecoveryInboxAllowedActions.Retry)
        ? "Retry"
        : AllowedActions.HasFlag(RecoveryInboxAllowedActions.Cleanup) ? "Finish cleanup" : "Unavailable";
    public bool HasPrimaryAction => AllowedActions.HasFlag(RecoveryInboxAllowedActions.Retry) ||
        AllowedActions.HasFlag(RecoveryInboxAllowedActions.Cleanup);
    public bool CanDiscard => AllowedActions.HasFlag(RecoveryInboxAllowedActions.Discard);
    public bool CanRetryOnCpu => AllowedActions.HasFlag(RecoveryInboxAllowedActions.RetryCpu);
}

internal sealed record RecoveryInboxView(
    RecoveryInboxLoadState LoadState,
    IReadOnlyList<RecoveryInboxItem> Items,
    bool CanGoBack,
    bool CanGoForward,
    string ListStatus,
    string? ActionStatus = null,
    bool ActionBusy = false);

internal sealed record RecoveryInboxActionResult(
    RecoveryResultCode Code,
    string Message,
    RecoveryState? State = null,
    bool HistoryCommitted = false,
    bool CleanupCompleted = false,
    bool AudioRetained = false);

internal sealed class RecoveryUiDispatcher
{
    private readonly Func<bool> _hasThreadAccess;
    private readonly Func<Action, bool> _tryEnqueue;

    internal RecoveryUiDispatcher(Func<bool> hasThreadAccess, Func<Action, bool> tryEnqueue)
    {
        _hasThreadAccess = hasThreadAccess ?? throw new ArgumentNullException(nameof(hasThreadAccess));
        _tryEnqueue = tryEnqueue ?? throw new ArgumentNullException(nameof(tryEnqueue));
    }

    internal Task<T> RunAsync<T>(
        CancellationToken token,
        Func<bool> isCurrent,
        Func<CancellationToken, Task<T>> operation)
    {
        ArgumentNullException.ThrowIfNull(isCurrent);
        ArgumentNullException.ThrowIfNull(operation);
        if (token.IsCancellationRequested) return Task.FromCanceled<T>(token);
        try
        {
            if (!isCurrent()) return Task.FromException<T>(new OperationCanceledException(token));
            return _hasThreadAccess()
                ? RunCurrentAsync(token, isCurrent, operation)
                : EnqueueAsync(token, isCurrent, operation);
        }
        catch (Exception error)
        {
            return Task.FromException<T>(error);
        }
    }

    private async Task<T> RunCurrentAsync<T>(
        CancellationToken token,
        Func<bool> isCurrent,
        Func<CancellationToken, Task<T>> operation)
    {
        EnsureCurrent(token, isCurrent);
        var result = await operation(token);
        EnsureCurrent(token, isCurrent);
        return result;
    }

    private Task<T> EnqueueAsync<T>(
        CancellationToken token,
        Func<bool> isCurrent,
        Func<CancellationToken, Task<T>> operation)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = 0; // 0 queued, 1 running, 2 settled/invalidated
        var cancellationRegistration = token.Register(() =>
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
                completion.TrySetCanceled(token);
        });

        Action callback = async () =>
        {
            if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return;
            try
            {
                var result = await RunCurrentAsync(token, isCurrent, operation);
                completion.TrySetResult(result);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || !SafeIsCurrent(isCurrent))
            {
                completion.TrySetCanceled(token.IsCancellationRequested ? token : new CancellationToken(true));
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
            }
            finally
            {
                Interlocked.Exchange(ref state, 2);
                cancellationRegistration.Dispose();
            }
        };

        bool accepted;
        try { accepted = _tryEnqueue(callback); }
        catch (Exception error)
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
                completion.TrySetException(error);
            cancellationRegistration.Dispose();
            return completion.Task;
        }
        if (!accepted && Interlocked.CompareExchange(ref state, 2, 0) == 0)
        {
            cancellationRegistration.Dispose();
            completion.TrySetException(new InvalidOperationException("The recovery UI is no longer available."));
        }
        else if (Volatile.Read(ref state) == 2)
        {
            cancellationRegistration.Dispose();
        }
        return completion.Task;
    }

    private static void EnsureCurrent(CancellationToken token, Func<bool> isCurrent)
    {
        token.ThrowIfCancellationRequested();
        if (!isCurrent()) throw new OperationCanceledException(token);
    }

    private static bool SafeIsCurrent(Func<bool> isCurrent)
    {
        try { return isCurrent(); }
        catch { return false; }
    }
}

internal static class RecoveryInboxSettlement
{
    internal static RecoveryInboxActionResult Describe(
        RecorderSnapshot snapshot,
        RecoveryInboxAction action,
        bool cancellationRequested)
    {
        var recovery = snapshot.Recovery;
        var code = recovery?.ResultCode ?? (recovery?.CleanupCompleted == true
            ? RecoveryResultCode.Success
            : RecoveryResultCode.UnavailableMetadata);
        var historyCommitted = snapshot.HistorySaved || recovery?.State == RecoveryState.SavedCleanupPending;
        if (cancellationRequested && !historyCommitted && recovery?.CleanupCompleted != true)
            code = RecoveryResultCode.Cancelled;
        var message = recovery?.CleanupCompleted == true
            ? historyCommitted
                ? "Transcript saved; local recovery audio cleanup completed."
                : "Local recovery audio cleanup completed."
            : historyCommitted
                ? "Transcript is saved; local recovery audio cleanup is still pending."
                : recovery?.AudioRetained == true
                    ? snapshot.Capture is not null && snapshot.CanRetry
                        ? code == RecoveryResultCode.Cancelled
                            ? "Retry stopped; local audio was kept. Review the current recording above to retry or discard its audio."
                            : "Local audio was kept. Review the current recording above to retry or discard its audio."
                        : code == RecoveryResultCode.Cancelled
                            ? "Retry stopped; local audio was kept. Refresh and review this item in History."
                            : "Local audio was kept. Refresh and review this item in History."
                    : snapshot.Message ?? (action is RecoveryInboxAction.Retry or RecoveryInboxAction.RetryCpu
                        ? "Retry did not complete. Refresh and review the selected item."
                        : "The recovery action did not complete. Refresh and try again.");
        return new(
            code,
            action == RecoveryInboxAction.RetryCpu ? "CPU requested. " + message : message,
            recovery?.State,
            historyCommitted,
            recovery?.CleanupCompleted == true,
            recovery?.AudioRetained == true);
    }
}

internal sealed class RecoveryInboxActionExecution
{
    internal RecoveryInboxActionExecution(
        RecoveryInboxAction action,
        RecoverySelection selection,
        CancellationToken token,
        Func<bool> isCurrent)
    {
        Action = action;
        Selection = selection;
        Token = token;
        _isCurrent = isCurrent;
    }

    private readonly Func<bool> _isCurrent;
    internal RecoveryInboxAction Action { get; }
    internal RecoverySelection Selection { get; }
    internal CancellationToken Token { get; }
    internal bool IsCurrent => _isCurrent();
}

internal sealed class RecoveryInboxFlow
{
    private readonly object _gate = new();
    private readonly TerminalOperations _lifetime;
    private readonly SemaphoreSlim _recorderGate;
    private readonly Func<bool> _reciprocalAdmissionAvailable;
    private readonly Func<string?, CancellationToken, Task<RecoveryListingResult>> _list;
    private readonly Action? _ownershipChanged;
    private readonly List<string?> _backCursors = [];
    private string? _currentCursor;
    private long _requestGeneration;
    private long _pageGeneration;
    private CancellationTokenSource? _listingCancellation;
    private RecoveryActionOwner? _actionOwner;
    private bool _closed;
    private RecoveryInboxView _snapshot = new(
        RecoveryInboxLoadState.NotLoaded,
        Array.Empty<RecoveryInboxItem>(),
        false,
        false,
        "Unfinished recordings have not been checked.");

    internal RecoveryInboxFlow(
        TerminalOperations lifetime,
        SemaphoreSlim recorderGate,
        Func<bool> reciprocalAdmissionAvailable,
        Func<string?, CancellationToken, Task<RecoveryListingResult>> list,
        Action? ownershipChanged = null)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _recorderGate = recorderGate ?? throw new ArgumentNullException(nameof(recorderGate));
        _reciprocalAdmissionAvailable = reciprocalAdmissionAvailable ?? throw new ArgumentNullException(nameof(reciprocalAdmissionAvailable));
        _list = list ?? throw new ArgumentNullException(nameof(list));
        _ownershipChanged = ownershipChanged;
    }

    internal RecoveryInboxView Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    internal bool ActionBusy
    {
        get { lock (_gate) return !_closed && _actionOwner is not null; }
    }

    internal bool RetryBusy
    {
        get
        {
            lock (_gate)
                return !_closed && _actionOwner?.Action is RecoveryInboxAction.Retry or RecoveryInboxAction.RetryCpu;
        }
    }

    internal void RefreshActionAdmission()
    {
        var enabled = _recorderGate.CurrentCount != 0 && CheckAdmission();
        RecoveryInboxItem[] items;
        lock (_gate)
        {
            enabled = enabled && !_closed && _actionOwner is null;
            items = _snapshot.Items.ToArray();
        }
        foreach (var item in items)
            item.SetActionControlsEnabled(enabled && item.AllowedActions != RecoveryInboxAllowedActions.None);
    }

    internal Task RefreshAsync()
    {
        lock (_gate)
        {
            if (_closed || _actionOwner is not null) return Task.CompletedTask;
            _backCursors.Clear();
            _currentCursor = null;
        }
        return LoadAsync(null, canGoBack: false);
    }

    internal Task NextAsync()
    {
        string? cursor;
        bool canGoBack;
        lock (_gate)
        {
            if (_closed) return Task.CompletedTask;
            if (_snapshot.LoadState is not (RecoveryInboxLoadState.Ready or RecoveryInboxLoadState.Empty) ||
                !_snapshot.CanGoForward)
                return Task.CompletedTask;
            cursor = _snapshot.CanGoForward ? _nextCursor : null;
            if (cursor is null) return Task.CompletedTask;
            _backCursors.Add(_currentCursor);
            _currentCursor = cursor;
            canGoBack = true;
        }
        return LoadAsync(cursor, canGoBack);
    }

    internal Task PreviousAsync()
    {
        string? cursor;
        bool canGoBack;
        lock (_gate)
        {
            if (_closed || _snapshot.LoadState is not (RecoveryInboxLoadState.Ready or RecoveryInboxLoadState.Empty) ||
                _backCursors.Count == 0)
                return Task.CompletedTask;
            var index = _backCursors.Count - 1;
            cursor = _backCursors[index];
            _backCursors.RemoveAt(index);
            _currentCursor = cursor;
            canGoBack = _backCursors.Count != 0;
        }
        return LoadAsync(cursor, canGoBack);
    }

    internal bool IsCurrent(RecoveryInboxItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_gate)
            return item.PageGeneration == _pageGeneration && _snapshot.Items.Any(candidate => ReferenceEquals(candidate, item));
    }

    internal Task<RecoveryInboxActionResult?> RunActionAsync(
        RecoveryInboxItem item,
        RecoveryInboxAction action,
        Func<RecoveryInboxActionExecution, Task<bool>> confirm,
        Func<RecoveryInboxActionExecution, Task<RecoveryInboxActionResult>> execute) =>
        RunActionCoreAsync(item, action, confirm, execute);

    internal void StopRetry()
    {
        CancellationTokenSource? cancellation;
        lock (_gate)
            cancellation = _actionOwner?.Action is RecoveryInboxAction.Retry or RecoveryInboxAction.RetryCpu
                ? _actionOwner.Cancellation
                : null;
        CancelSafely(cancellation);
    }

    internal void Close()
    {
        CancellationTokenSource? listing;
        CancellationTokenSource? action;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            checked { _requestGeneration++; _pageGeneration++; }
            listing = _listingCancellation;
            action = _actionOwner?.Cancellation;
            _listingCancellation = null;
            _snapshot = new(
                RecoveryInboxLoadState.Closed,
                Array.Empty<RecoveryInboxItem>(),
                false,
                false,
                "Unfinished recordings closed.",
                ActionStatus: null,
                ActionBusy: false);
        }
        CancelSafely(listing);
        CancelSafely(action);
        NotifyOwnershipChanged();
    }

    private string? _nextCursor;

    private async Task LoadAsync(string? cursor, bool canGoBack)
    {
        using var lease = _lifetime.Enter();
        if (lease is null) return;
        long requestGeneration;
        long pageGeneration;
        CancellationTokenSource owner;
        CancellationTokenSource? prior;
        lock (_gate)
        {
            if (_closed) return;
            prior = _listingCancellation;
            owner = new CancellationTokenSource();
            _listingCancellation = owner;
            requestGeneration = checked(++_requestGeneration);
            pageGeneration = checked(++_pageGeneration);
            _snapshot = _snapshot with
            {
                LoadState = RecoveryInboxLoadState.Loading,
                Items = Array.Empty<RecoveryInboxItem>(),
                CanGoBack = canGoBack,
                CanGoForward = false,
                ListStatus = "Checking local unfinished recordings…"
            };
        }
        CancelSafely(prior);

        RecoveryListingResult result;
        try { result = await _list(cursor, owner.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            result = new(RecoveryResultCode.Cancelled, "Recovery listing was cancelled.", null);
        }
        catch
        {
            result = new(RecoveryResultCode.UnavailableMetadata,
                "Unfinished recordings could not be checked.", null);
        }

        lock (_gate)
        {
            if (_closed || requestGeneration != _requestGeneration || !ReferenceEquals(_listingCancellation, owner))
            {
                owner.Dispose();
                return;
            }
            _listingCancellation = null;
            if (result.Code != RecoveryResultCode.Success || result.Page is null)
            {
                _nextCursor = null;
                _snapshot = _snapshot with
                {
                    LoadState = result.Code == RecoveryResultCode.Cancelled
                        ? RecoveryInboxLoadState.Cancelled
                        : RecoveryInboxLoadState.Failed,
                    Items = Array.Empty<RecoveryInboxItem>(),
                    CanGoForward = false,
                    ListStatus = result.Message
                };
                owner.Dispose();
                return;
            }

            var items = result.Page.Items.Select(summary => new RecoveryInboxItem(
                pageGeneration,
                summary,
                AllowedActions(summary))).ToArray();
            _nextCursor = result.Page.HasMore ? result.Page.NextCursor : null;
            _snapshot = _snapshot with
            {
                LoadState = items.Length == 0 ? RecoveryInboxLoadState.Empty : RecoveryInboxLoadState.Ready,
                Items = items,
                CanGoBack = canGoBack,
                CanGoForward = result.Page.HasMore && result.Page.NextCursor is not null,
                ListStatus = items.Length == 0
                    ? "No unfinished recordings were found on this page."
                    : "Unfinished recordings loaded."
            };
            owner.Dispose();
        }
    }

    private async Task<RecoveryInboxActionResult?> RunActionCoreAsync(
        RecoveryInboxItem item,
        RecoveryInboxAction action,
        Func<RecoveryInboxActionExecution, Task<bool>> confirm,
        Func<RecoveryInboxActionExecution, Task<RecoveryInboxActionResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(confirm);
        ArgumentNullException.ThrowIfNull(execute);
        using var lifetimeLease = _lifetime.Enter();
        if (lifetimeLease is null || !ActionAllowed(item, action)) return null;
        if (!CheckAdmission()) return PublishAdmissionUnavailable();
        if (!_recorderGate.Wait(0)) return PublishAdmissionUnavailable();

        RecoveryActionOwner? owner = null;
        CancellationTokenSource? listing = null;
        var gateOwned = true;
        try
        {
            if (!ActionAllowed(item, action)) return null;
            if (!CheckAdmission()) return PublishAdmissionUnavailable();
            lock (_gate)
            {
                if (_closed || _actionOwner is not null || !ActionAllowedLocked(item, action))
                    return null;
                owner = new RecoveryActionOwner(action, item.Summary.Selection!);
                _actionOwner = owner;
                listing = _listingCancellation;
                _listingCancellation = null;
                checked { _requestGeneration++; }
                owner.Execution = new(
                    action,
                    owner.Selection,
                    owner.Cancellation.Token,
                    () => ActionOwnerIsCurrent(owner));
                _snapshot = _snapshot with
                {
                    ActionBusy = true,
                    ActionStatus = action == RecoveryInboxAction.RetryCpu
                        ? "CPU requested for this local recording. The same model will be used; saved device settings stay unchanged."
                        : action == RecoveryInboxAction.Retry
                        ? "Retrying this local recording…"
                        : "Waiting for confirmation…"
                };
            }
            CancelSafely(listing);
            NotifyOwnershipChanged();

            bool confirmed;
            try { confirmed = await confirm(owner.Execution!).ConfigureAwait(false); }
            catch (OperationCanceledException) when (owner.Cancellation.IsCancellationRequested) { confirmed = false; }
            catch { confirmed = false; }
            if (!ActionOwnerIsCurrent(owner) || !confirmed)
            {
                lock (_gate)
                {
                    if (!_closed && ReferenceEquals(_actionOwner, owner))
                        _snapshot = _snapshot with { ActionStatus = "No recovery changes were made." };
                }
                return null;
            }

            RecoveryInboxActionResult result;
            owner.ExecutionStarted = true;
            try { result = await execute(owner.Execution!).ConfigureAwait(false); }
            catch (OperationCanceledException) when (owner.Cancellation.IsCancellationRequested)
            {
                result = new(
                    RecoveryResultCode.Cancelled,
                    "Recovery stopped. Check the current item before choosing another action.",
                    owner.Selection.State,
                    AudioRetained: action is RecoveryInboxAction.Retry or RecoveryInboxAction.RetryCpu);
            }
            catch
            {
                result = new(
                    RecoveryResultCode.UnavailableMetadata,
                    "The recovery action could not complete. Refresh the unfinished recordings list and try again.",
                    owner.Selection.State);
            }

            lock (_gate)
            {
                if (!_closed && ReferenceEquals(_actionOwner, owner))
                    _snapshot = _snapshot with { ActionStatus = result.Message };
            }
            return result;
        }
        finally
        {
            var refresh = false;
            if (owner is not null)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_actionOwner, owner))
                    {
                        _actionOwner = null;
                        refresh = !_closed && owner.ExecutionStarted;
                        if (!_closed) _snapshot = _snapshot with { ActionBusy = false };
                    }
                }
                owner.Cancellation.Dispose();
            }
            if (gateOwned)
            {
                _recorderGate.Release();
                gateOwned = false;
            }
            NotifyOwnershipChanged();
            if (refresh) await RefreshAsync().ConfigureAwait(false);
        }
    }

    private bool ActionAllowed(RecoveryInboxItem item, RecoveryInboxAction action)
    {
        lock (_gate) return ActionAllowedLocked(item, action);
    }

    private bool ActionAllowedLocked(RecoveryInboxItem item, RecoveryInboxAction action)
    {
        if (_closed || _actionOwner is not null || item.Summary.Selection is null ||
            item.PageGeneration != _pageGeneration ||
            !_snapshot.Items.Any(candidate => ReferenceEquals(candidate, item)))
            return false;
        var flag = action switch
        {
            RecoveryInboxAction.Retry => RecoveryInboxAllowedActions.Retry,
            RecoveryInboxAction.RetryCpu => RecoveryInboxAllowedActions.RetryCpu,
            RecoveryInboxAction.Discard => RecoveryInboxAllowedActions.Discard,
            RecoveryInboxAction.Cleanup => RecoveryInboxAllowedActions.Cleanup,
            _ => RecoveryInboxAllowedActions.None
        };
        return flag != RecoveryInboxAllowedActions.None && item.AllowedActions.HasFlag(flag);
    }

    private bool ActionOwnerIsCurrent(RecoveryActionOwner owner)
    {
        lock (_gate)
            return !_closed && ReferenceEquals(_actionOwner, owner) && !owner.Cancellation.IsCancellationRequested;
    }

    private bool CheckAdmission()
    {
        try { return _reciprocalAdmissionAvailable(); }
        catch { return false; }
    }

    private RecoveryInboxActionResult PublishAdmissionUnavailable()
    {
        const string message = "Finish the current recording or local settings operation, then try this recovery action again.";
        lock (_gate)
        {
            if (!_closed) _snapshot = _snapshot with { ActionStatus = message };
        }
        NotifyOwnershipChanged();
        return new(RecoveryResultCode.Busy, message);
    }

    private void NotifyOwnershipChanged()
    {
        try { _ownershipChanged?.Invoke(); }
        catch { }
    }

    private static void CancelSafely(CancellationTokenSource? cancellation)
    {
        if (cancellation is null) return;
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static RecoveryInboxAllowedActions AllowedActions(RecoverySummary summary)
    {
        var selection = summary.Selection;
        if (!summary.IsAvailable || selection is null || selection.RecordingId == Guid.Empty ||
            selection.Revision == Guid.Empty || summary.State != selection.State)
            return RecoveryInboxAllowedActions.None;
        return selection.State == RecoveryState.Pending
            ? RecoveryInboxAllowedActions.Retry | RecoveryInboxAllowedActions.Discard |
                (summary.CanRetryOnCpu ? RecoveryInboxAllowedActions.RetryCpu : RecoveryInboxAllowedActions.None)
            : RecoveryInboxAllowedActions.Cleanup;
    }

    private sealed class RecoveryActionOwner(
        RecoveryInboxAction action,
        RecoverySelection selection)
    {
        internal RecoveryInboxAction Action { get; } = action;
        internal RecoverySelection Selection { get; } = selection;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal RecoveryInboxActionExecution? Execution { get; set; }
        internal bool ExecutionStarted { get; set; }
    }
}
