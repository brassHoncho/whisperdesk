namespace WhisperDesk.Core;

public sealed class RecoveryService
{
    private readonly NativeStore _store;
    private readonly AppPaths _paths;

    public RecoveryService(NativeStore store, AppPaths paths)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        if (!string.Equals(Path.GetFullPath(store.DatabasePath), Path.GetFullPath(paths.Database), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The recovery service store and paths must identify the same database.", nameof(paths));
    }

    public RecoverySession CreateLiveOwner(Guid recordingId, DateTimeOffset createdUtc, RecorderRequest request, CaptureResult capture)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(capture);
        if (recordingId == Guid.Empty || capture.SessionId != recordingId)
            throw new ArgumentException("The recovery owner requires the original recording identity.", nameof(recordingId));
        var draft = new RecoveryRegistrationDraft(recordingId, createdUtc, request, capture);
        return RecoverySession.CreateLive(_store, _paths, draft);
    }

    public async Task<RecoveryPage> ListAsync(string? cursor = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(_paths.Database)) return new([], false, null);
        using var guard = RecoveryStoreLease.Acquire(_store, _paths, exclusive: false);
        return await _store.ListPendingAsync(guard, cursor, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RecoveryOpenResult> OpenSelectedAsync(RecoverySelection selection, CancellationToken cancellationToken = default)
    {
        if (selection.RecordingId == Guid.Empty || selection.Revision == Guid.Empty)
            return new(RecoveryResultCode.UnavailableMetadata, "The selected recovery item is unavailable.", null);
        RecoveryStoreLease? lease = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lease = RecoveryStoreLease.Acquire(_store, _paths, exclusive: true);
            var descriptor = await _store.SelectPendingAsync(lease, selection, cancellationToken).ConfigureAwait(false);
            if (descriptor is null)
            {
                lease.Dispose();
                return new(RecoveryResultCode.UnavailableMetadata, "The selected recovery item is stale or unavailable.", null);
            }
            var session = RecoverySession.CreateSelected(_store, lease, descriptor);
            lease = null;
            return new(RecoveryResultCode.Success, "Recovery ownership acquired.", session);
        }
        catch (OperationCanceledException)
        {
            return new(RecoveryResultCode.Cancelled, "Recovery selection was cancelled.", null);
        }
        catch (RecoveryLeaseException error)
        {
            return new(error.Code, error.Message, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or ArgumentException or InvalidOperationException or OverflowException)
        {
            return new(RecoveryResultCode.UnavailableMetadata, "The selected recovery metadata is unavailable.", null);
        }
        finally { lease?.Dispose(); }
    }
}
