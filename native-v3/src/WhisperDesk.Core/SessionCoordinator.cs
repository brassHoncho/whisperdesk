namespace WhisperDesk.Core;

public enum SessionState { Idle, Recording, Transcribing, Cancelling, Completed, Error, Starting }

public sealed record SessionSnapshot(Guid? SessionId, SessionState State, TranscriptionResult? Result, TranscriptionException? Error, long Revision = 0);

public sealed class SessionCoordinator
{
    private readonly object _gate = new();
    private readonly object _notificationGate = new();
    private readonly SortedDictionary<long, SessionSnapshot> _notifications = new();
    private bool _publishing;
    private long _revision;
    private long _nextPublishedRevision = 1;
    private readonly LocalOnlyProviderPolicy _policy;
    private Guid? _sessionId;
    private SessionState _state = SessionState.Idle;
    private CancellationTokenSource? _activeCancellation;
    private TranscriptionResult? _result;
    private TranscriptionException? _error;

    public SessionCoordinator(LocalOnlyProviderPolicy? policy = null) => _policy = policy ?? new();

    public event EventHandler<SessionSnapshot>? Changed;

    public SessionSnapshot Snapshot
    {
        get { lock (_gate) return SnapshotUnsafe(); }
    }

    public Guid StartRecording()
    {
        SessionSnapshot snapshot;
        Guid id;
        lock (_gate)
        {
            if (_state is SessionState.Recording or SessionState.Transcribing or SessionState.Cancelling)
                throw new InvalidOperationException("A session is already active.");
            _activeCancellation?.Dispose();
            _activeCancellation = new CancellationTokenSource();
            _sessionId = id = Guid.NewGuid();
            _state = SessionState.Recording;
            _result = null;
            _error = null;
            snapshot = ChangedSnapshotUnsafe();
        }
        Publish(snapshot);
        return id;
    }

    public async Task<TranscriptionResult?> StopAndTranscribeAsync(
        string audioPath, ITranscriptionProvider provider, string language = "en",
        IReadOnlyList<string>? vocabulary = null, CancellationToken cancellationToken = default)
    {
        Guid sessionId;
        CancellationToken token;
        SessionSnapshot snapshot;
        TranscriptionException? policyError = null;
        lock (_gate)
        {
            if (_state != SessionState.Recording || _sessionId is null || _activeCancellation is null)
                throw new InvalidOperationException("No recording session is active.");
            sessionId = _sessionId.Value;
            try { _policy.DemandAllowed(sessionId, provider.Capabilities); }
            catch (TranscriptionException ex)
            {
                _state = SessionState.Error;
                _error = ex;
                snapshot = ChangedSnapshotUnsafe();
                policyError = ex;
                token = default;
                goto PolicyEvaluated;
            }
            _state = SessionState.Transcribing;
            token = _activeCancellation.Token;
            snapshot = ChangedSnapshotUnsafe();
        PolicyEvaluated:;
        }
        Publish(snapshot);
        if (policyError is not null) throw policyError;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken);
        using var invalidation = linked.Token.Register(() => InvalidateCancelledSession(sessionId));
        try
        {
            var request = new TranscriptionRequest(sessionId, audioPath, language, vocabulary);
            var result = await provider.TranscribeAsync(request, linked.Token).ConfigureAwait(false);
            if (result.SessionId != sessionId)
                throw new TranscriptionException(TranscriptionErrorCode.ProviderFailed, "Provider returned a mismatched session ID.");
            lock (_gate)
            {
                if (_sessionId != sessionId || _state != SessionState.Transcribing) return null;
                _result = result;
                _state = SessionState.Completed;
                snapshot = ChangedSnapshotUnsafe();
            }
            Publish(snapshot);
            return result;
        }
        catch (OperationCanceledException)
        {
            InvalidateCancelledSession(sessionId);
            return null;
        }
        catch (Exception ex)
        {
            var typed = SanitizeProviderException(ex);
            lock (_gate)
            {
                if (_sessionId != sessionId) return null;
                _state = SessionState.Error;
                _error = typed;
                snapshot = ChangedSnapshotUnsafe();
            }
            Publish(snapshot);
            throw typed;
        }
    }

    public void Cancel()
    {
        CancellationTokenSource? cancellation;
        SessionSnapshot snapshot;
        lock (_gate)
        {
            if (_state is not (SessionState.Recording or SessionState.Transcribing)) return;
            _state = SessionState.Cancelling;
            _sessionId = null; // invalidate before provider shutdown
            cancellation = _activeCancellation;
            snapshot = ChangedSnapshotUnsafe();
        }
        Publish(snapshot);
        cancellation?.Cancel();
        lock (_gate)
        {
            if (_state == SessionState.Cancelling) _state = SessionState.Idle;
            snapshot = ChangedSnapshotUnsafe();
        }
        Publish(snapshot);
    }

    private void InvalidateCancelledSession(Guid sessionId)
    {
        SessionSnapshot? snapshot = null;
        lock (_gate)
        {
            if (_sessionId == sessionId || (_sessionId is null && _state == SessionState.Cancelling))
            {
                _sessionId = null;
                _state = SessionState.Idle;
                snapshot = ChangedSnapshotUnsafe();
            }
        }
        if (snapshot is not null) Publish(snapshot);
    }

    private void Publish(SessionSnapshot snapshot)
    {
        lock (_notificationGate)
        {
            _notifications.Add(snapshot.Revision, snapshot);
            if (_publishing) return;
            _publishing = true;
        }

        while (true)
        {
            lock (_notificationGate)
            {
                if (!_notifications.Remove(_nextPublishedRevision, out var next)) { _publishing = false; return; }
                _nextPublishedRevision++;
                snapshot = next;
            }
            var handlers = Changed?.GetInvocationList();
            if (handlers is null) continue;
            foreach (EventHandler<SessionSnapshot> handler in handlers)
            {
                try { handler(this, snapshot); }
                catch { /* UI observers must not corrupt coordinator ordering/state. */ }
            }
        }
    }

    private SessionSnapshot SnapshotUnsafe() => new(_sessionId, _state, _result, _error, _revision);
    private SessionSnapshot ChangedSnapshotUnsafe() => new(_sessionId, _state, _result, _error, ++_revision);

    private static TranscriptionException SanitizeProviderException(Exception exception)
    {
        var code = exception is TranscriptionException typed ? typed.Code : TranscriptionErrorCode.ProviderFailed;
        var message = code switch
        {
            TranscriptionErrorCode.ModelMissing => "The configured local model is missing.",
            TranscriptionErrorCode.ModelHashMismatch => "The configured model failed integrity validation.",
            TranscriptionErrorCode.RuntimeMissing => "The configured transcription runtime is unavailable.",
            TranscriptionErrorCode.AudioInvalid => "The captured audio is invalid.",
            TranscriptionErrorCode.MicrophoneUnavailable => "The microphone is unavailable.",
            TranscriptionErrorCode.MicrophoneAccessDenied => "Windows denied microphone access. Review microphone settings and try again.",
            TranscriptionErrorCode.Cancelled => "Transcription was cancelled.",
            TranscriptionErrorCode.PrivacyDenied => "The provider is not allowed for this session.",
            _ => "The provider failed."
        };
        return new(code, message);
    }
}
