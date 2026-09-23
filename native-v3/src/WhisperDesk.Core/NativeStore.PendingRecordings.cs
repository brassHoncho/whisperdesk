using System.Globalization;
using Microsoft.Data.Sqlite;

namespace WhisperDesk.Core;

internal sealed class RecoveryStoreTestHooks
{
    internal Func<CancellationToken, Task>? BeforePendingInsertAsync { get; init; }
    internal Func<CancellationToken, Task>? BeforeOpenReadAsync { get; init; }
    internal Func<CancellationToken, Task>? BeforeHistoryCommitAsync { get; init; }
    internal Func<Task>? AfterHistoryCommitAsync { get; init; }
    internal Func<CancellationToken, Task>? BeforeCleanupArtifactAsync { get; init; }
    internal Func<CancellationToken, Task>? BeforeReconcileAsync { get; init; }
    internal Action? AfterPendingInsertBeforeCommit { get; init; }
    internal Action? AfterPendingCommit { get; init; }
    internal Action? AfterHistoryInsertBeforeStateUpdate { get; init; }
    internal Action? AfterStateUpdateBeforeCommit { get; init; }
    internal Action? AfterHistoryCommit { get; init; }
    internal Action? AfterRemovalCommit { get; init; }
}

internal sealed record RecoveryStoreMutation(RecoveryResultCode Code, PendingRecording? Descriptor, bool HistoryCommitted = false);
internal enum RecoveryReconcileStatus { Absent, Identical, Conflict }
internal sealed record RecoveryReconcileResult(RecoveryReconcileStatus Status, PendingRecording? Descriptor = null);

public sealed partial class NativeStore
{
    private const int RecoveryCommandTimeoutSeconds = 5;
    private static readonly string[] PendingColumns =
    [
        "recording_id", "descriptor_version", "created_utc", "reason", "state", "revision", "wav_leaf",
        "sessions_volume_hex", "sessions_file_hex", "database_volume_hex", "database_file_hex", "wav_volume_hex", "wav_file_hex",
        "accepted_samples", "committed_samples", "wav_bytes", "wav_sha256", "provider_kind", "provider_id", "model_sha256",
        "expected_model_bytes", "requested_device", "runtime_selection", "profile", "vocabulary_json"
    ];

    internal RecoveryStoreTestHooks RecoveryHooks { get; set; } = new();

    internal async Task<RecoveryStoreMutation> InsertPendingAsync(RecoveryStoreLease lease, PendingRecording descriptor, CancellationToken ct)
    {
        if (RecoveryHooks.BeforePendingInsertAsync is { } beforePendingInsert)
            await beforePendingInsert(ct).ConfigureAwait(false);
        lease.DemandCurrent(this);
        await using var connection = CreateRecoveryConnection(lease.DatabaseIdentity.FinalPath, SqliteOpenMode.ReadWrite);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            await DemandRecoverySchemaAsync(connection, transaction, ct).ConfigureAwait(false);
            lease.DemandCurrent(this);
            var existing = await ReadDescriptorAsync(connection, transaction, descriptor.RecordingId, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return DescriptorEquals(existing, descriptor) && existing.State == RecoveryState.Pending
                    ? new(RecoveryResultCode.Success, existing)
                    : new(RecoveryResultCode.Conflict, null);
            }

            await using var command = CreateRecoveryCommand(connection, transaction, """
                INSERT INTO pending_recordings(
                    recording_id,descriptor_version,created_utc,reason,state,revision,wav_leaf,
                    sessions_volume_hex,sessions_file_hex,database_volume_hex,database_file_hex,wav_volume_hex,wav_file_hex,
                    accepted_samples,committed_samples,wav_bytes,wav_sha256,provider_kind,provider_id,model_sha256,
                    expected_model_bytes,requested_device,runtime_selection,profile,vocabulary_json)
                VALUES($recording,1,$created,'no_speech','pending',$revision,$leaf,
                    $sessionsVolume,$sessionsFile,$databaseVolume,$databaseFile,$wavVolume,$wavFile,
                    $accepted,$committed,$wavBytes,$wavSha,$kind,$provider,$modelSha,$modelBytes,$device,$runtime,$profile,$vocabulary)
                """);
            BindDescriptor(command, descriptor);
            try { await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (SqliteException error) when (error.SqliteErrorCode == 19)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return new(RecoveryResultCode.Conflict, null);
            }
            RecoveryHooks.AfterPendingInsertBeforeCommit?.Invoke();
            lease.DemandCurrent(this);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            RecoveryHooks.AfterPendingCommit?.Invoke();
            return new(RecoveryResultCode.Success, descriptor);
        }
        catch
        {
            await RecoveryTryRollbackAsync(transaction).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<RecoveryPage> ListPendingAsync(RecoveryStoreLease guard, string? cursor, CancellationToken ct)
    {
        var (hasCursor, afterRowId) = ParseCursor(cursor);
        guard.DemandCurrent(this);
        await using var connection = CreateRecoveryConnection(guard.DatabaseIdentity.FinalPath, SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await DemandRecoverySchemaAsync(connection, transaction, ct).ConfigureAwait(false);
        guard.DemandCurrent(this);
        await using var command = CreateRecoveryCommand(connection, transaction, """
            SELECT rowid,
              CASE WHEN typeof(recording_id)='text' AND length(CAST(recording_id AS BLOB))<=36 THEN recording_id END,
              CASE WHEN typeof(revision)='text' AND length(CAST(revision AS BLOB))<=36 THEN revision END,
              CASE WHEN typeof(state)='text' AND length(CAST(state AS BLOB))<=21 THEN state END,
              CASE WHEN typeof(created_utc)='text' AND length(CAST(created_utc AS BLOB))<=28 THEN created_utc END,
              CASE WHEN typeof(provider_id)='text' AND length(CAST(provider_id AS BLOB))<=512 THEN provider_id END,
              CASE WHEN typeof(profile)='text' AND length(CAST(profile AS BLOB))<=1024 THEN profile END,
              CASE WHEN
                typeof(descriptor_version)='integer' AND descriptor_version=1 AND
                typeof(reason)='text' AND reason='no_speech' AND
                typeof(wav_leaf)='text' AND length(wav_leaf)=77 AND length(CAST(wav_leaf AS BLOB))=77 AND
                substr(wav_leaf,1,8)='capture-' AND substr(wav_leaf,9,32)=replace(recording_id,'-','') AND
                substr(wav_leaf,41,1)='-' AND substr(wav_leaf,42,32) NOT GLOB '*[^0-9a-f]*' AND substr(wav_leaf,74,4)='.wav' AND
                typeof(sessions_volume_hex)='text' AND length(sessions_volume_hex)=16 AND sessions_volume_hex NOT GLOB '*[^0-9a-f]*' AND
                typeof(sessions_file_hex)='text' AND length(sessions_file_hex)=16 AND sessions_file_hex NOT GLOB '*[^0-9a-f]*' AND
                typeof(database_volume_hex)='text' AND length(database_volume_hex)=16 AND database_volume_hex NOT GLOB '*[^0-9a-f]*' AND
                typeof(database_file_hex)='text' AND length(database_file_hex)=16 AND database_file_hex NOT GLOB '*[^0-9a-f]*' AND
                typeof(wav_volume_hex)='text' AND length(wav_volume_hex)=16 AND wav_volume_hex NOT GLOB '*[^0-9a-f]*' AND
                typeof(wav_file_hex)='text' AND length(wav_file_hex)=16 AND wav_file_hex NOT GLOB '*[^0-9a-f]*' AND
                typeof(accepted_samples)='integer' AND accepted_samples>0 AND accepted_samples<=28800000 AND
                typeof(committed_samples)='integer' AND committed_samples=accepted_samples AND
                typeof(wav_bytes)='integer' AND wav_bytes=44+(accepted_samples*2) AND
                typeof(wav_sha256)='text' AND length(wav_sha256)=64 AND wav_sha256 NOT GLOB '*[^0-9a-f]*' AND
                typeof(provider_kind)='text' AND provider_kind IN ('WhisperCpp','Nemo','NemoNative') AND
                typeof(provider_id)='text' AND length(provider_id) BETWEEN 1 AND 128 AND length(CAST(provider_id AS BLOB))<=512 AND
                typeof(model_sha256)='text' AND length(model_sha256)=64 AND model_sha256 NOT GLOB '*[^0-9a-f]*' AND
                typeof(expected_model_bytes)='integer' AND expected_model_bytes>=0 AND
                (provider_kind!='NemoNative' OR expected_model_bytes>0) AND
                typeof(requested_device)='integer' AND requested_device BETWEEN -1 AND 32 AND
                typeof(runtime_selection)='text' AND runtime_selection IN ('','builtin-speech-cpu-v1') AND
                typeof(profile)='text' AND length(profile)<=256 AND length(CAST(profile AS BLOB))<=1024 AND
                typeof(vocabulary_json)='text' AND length(CAST(vocabulary_json AS BLOB)) BETWEEN 2 AND 2097152 AND
                CASE WHEN json_valid(vocabulary_json) THEN
                  json_type(vocabulary_json)='array' AND json_array_length(vocabulary_json)<=4096 AND json(vocabulary_json)=vocabulary_json AND
                  NOT EXISTS(
                    SELECT 1 FROM json_each(vocabulary_json) AS vocabulary_entry
                    WHERE vocabulary_entry.type!='object' OR
                      (SELECT count(*) FROM json_each(vocabulary_entry.value))!=4 OR
                      (SELECT group_concat(key,',') FROM json_each(vocabulary_entry.value))!='id,profile,spoken,replacement' OR
                      json_type(vocabulary_entry.value,'$.id')!='integer' OR
                      json_type(vocabulary_entry.value,'$.profile')!='text' OR
                      json_type(vocabulary_entry.value,'$.spoken')!='text' OR
                      json_type(vocabulary_entry.value,'$.replacement')!='text' OR
                      json_extract(vocabulary_entry.value,'$.profile')!=profile OR
                      length(json_extract(vocabulary_entry.value,'$.profile'))>256 OR
                      length(CAST(json_extract(vocabulary_entry.value,'$.profile') AS BLOB))>1024 OR
                      length(json_extract(vocabulary_entry.value,'$.spoken'))>4096 OR
                      length(CAST(json_extract(vocabulary_entry.value,'$.spoken') AS BLOB))>16384 OR
                      length(json_extract(vocabulary_entry.value,'$.replacement'))>4096 OR
                      length(CAST(json_extract(vocabulary_entry.value,'$.replacement') AS BLOB))>16384)
                ELSE 0 END
                THEN 1 ELSE 0 END,
              CASE WHEN typeof(provider_kind)='text' AND provider_kind='NemoNative' AND
                typeof(requested_device)='integer' AND requested_device BETWEEN 0 AND 32
                THEN 1 ELSE 0 END
            FROM pending_recordings
            WHERE ($hasCursor=0 OR rowid>$after)
            ORDER BY rowid
            LIMIT 101
            """);
        command.Parameters.AddWithValue("$hasCursor", hasCursor ? 1 : 0);
        command.Parameters.AddWithValue("$after", afterRowId);
        var rows = new List<(long RowId, RecoverySummary Summary)>(101);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var rowId = reader.GetInt64(0);
            RecoverySummary summary;
            if (reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3) || reader.IsDBNull(4) || reader.IsDBNull(5) || reader.IsDBNull(6) || reader.GetInt64(7) != 1 ||
                !TryCanonicalGuid(reader.GetString(1), out var recordingId) || !TryCanonicalGuid(reader.GetString(2), out var revision) ||
                !TryState(reader.GetString(3), out var state) || !TryCreated(reader.GetString(4), out var created))
            {
                summary = new(null, "Unavailable", "", null, false, null);
            }
            else
            {
                var provider = reader.GetString(5);
                var profile = reader.GetString(6);
                var valid = IsBoundedText(provider, 128, 512, false) && IsBoundedText(profile, 256, 1024, true);
                summary = valid
                    ? new(created, provider, profile, state, true, new(recordingId, revision, state))
                        { CanRetryOnCpu = state == RecoveryState.Pending && reader.GetInt64(8) == 1 }
                    : new(null, "Unavailable", "", null, false, null);
            }
            rows.Add((rowId, summary));
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        var hasMore = rows.Count == 101;
        var selected = rows.Take(100).ToArray();
        var next = hasMore && selected.Length != 0 ? FormatCursor(selected[^1].RowId) : null;
        return new(Array.AsReadOnly(selected.Select(static item => item.Summary).ToArray()), hasMore, next);
    }

    internal async Task<PendingRecording?> SelectPendingAsync(RecoveryStoreLease lease, RecoverySelection selection, CancellationToken ct)
    {
        lease.DemandCurrent(this);
        await using var connection = CreateRecoveryConnection(lease.DatabaseIdentity.FinalPath, SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await DemandRecoverySchemaAsync(connection, transaction, ct).ConfigureAwait(false);
        var descriptor = await ReadDescriptorAsync(connection, transaction, selection.RecordingId, ct).ConfigureAwait(false);
        lease.DemandCurrent(this);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        if (descriptor is null || descriptor.Revision != selection.Revision || descriptor.State != selection.State) return null;
        RecoveryArtifact.DemandBinding(lease, descriptor);
        return descriptor;
    }

    internal async Task<RecoveryReconcileResult> ReconcilePendingAsync(RecoveryStoreLease lease, PendingRecording expected, CancellationToken ct)
    {
        if (RecoveryHooks.BeforeReconcileAsync is { } beforeReconcile)
            await beforeReconcile(ct).ConfigureAwait(false);
        lease.DemandCurrent(this);
        await using var connection = CreateRecoveryConnection(lease.DatabaseIdentity.FinalPath, SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await DemandRecoverySchemaAsync(connection, transaction, ct).ConfigureAwait(false);
        var current = await ReadDescriptorAsync(connection, transaction, expected.RecordingId, ct).ConfigureAwait(false);
        lease.DemandCurrent(this);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        if (current is null) return new(RecoveryReconcileStatus.Absent);
        if (!ImmutableDescriptorEquals(current, expected)) return new(RecoveryReconcileStatus.Conflict);
        RecoveryArtifact.DemandBinding(lease, current);
        return new(RecoveryReconcileStatus.Identical, current);
    }

    internal async Task<RecoveryStoreMutation> AdmitRecoveryCleanupAsync(RecoveryStoreLease lease, PendingRecording expected, CancellationToken ct)
    {
        if (expected.State is not (RecoveryState.DiscardRequested or RecoveryState.SavedCleanupPending))
            return new(RecoveryResultCode.Conflict, null);
        lease.DemandCurrent(this);
        await using var connection = CreateRecoveryConnection(lease.DatabaseIdentity.FinalPath, SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await DemandRecoverySchemaAsync(connection, transaction, ct).ConfigureAwait(false);
        var current = await ReadDescriptorAsync(connection, transaction, expected.RecordingId, ct).ConfigureAwait(false);
        lease.DemandCurrent(this);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        if (current is null || !DescriptorEquals(current, expected) || current.State is not (RecoveryState.DiscardRequested or RecoveryState.SavedCleanupPending))
            return new(RecoveryResultCode.Conflict, null);
        RecoveryArtifact.DemandBinding(lease, current);
        return new(RecoveryResultCode.Success, expected);
    }

    internal async Task<RecoveryStoreMutation> CommitRecoveryTranscriptAsync(
        RecoveryStoreLease lease, PendingRecording expected, TranscriptRecord transcript, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lease.DemandCurrent(this);
        await using var connection = CreateRecoveryConnection(lease.DatabaseIdentity.FinalPath, SqliteOpenMode.ReadWrite);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            await DemandRecoverySchemaAsync(connection, transaction, ct).ConfigureAwait(false);
            var current = await ReadDescriptorAsync(connection, transaction, expected.RecordingId, ct).ConfigureAwait(false);
            if (current is null || !ImmutableDescriptorEquals(current, expected))
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return new(RecoveryResultCode.Conflict, null);
            }
            if (current.State == RecoveryState.SavedCleanupPending)
            {
                var identical = await TranscriptIsIdenticalAsync(connection, transaction, transcript).ConfigureAwait(false);
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return identical ? new(RecoveryResultCode.Success, current, true) : new(RecoveryResultCode.Conflict, null);
            }
            if (current.State != RecoveryState.Pending || current.Revision != expected.Revision || expected.State != RecoveryState.Pending)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return new(RecoveryResultCode.Conflict, null);
            }

            var transcriptExists = await TranscriptExistsAsync(connection, transaction, transcript.Id).ConfigureAwait(false);
            if (transcriptExists && !await TranscriptIsIdenticalAsync(connection, transaction, transcript).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return new(RecoveryResultCode.Conflict, null);
            }
            if (!transcriptExists)
            {
                await using var insert = CreateRecoveryCommand(connection, transaction,
                    "INSERT INTO transcripts(id,text,created_utc,provider_id) VALUES($id,$text,$created,$provider)");
                insert.Parameters.AddWithValue("$id", transcript.Id);
                insert.Parameters.AddWithValue("$text", transcript.Text);
                insert.Parameters.AddWithValue("$created", transcript.CreatedUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                insert.Parameters.AddWithValue("$provider", transcript.ProviderId);
                try { await insert.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (SqliteException error) when (error.SqliteErrorCode == 19)
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    return new(RecoveryResultCode.Conflict, null);
                }
            }
            RecoveryHooks.AfterHistoryInsertBeforeStateUpdate?.Invoke();
            var updated = current.WithState(RecoveryState.SavedCleanupPending, Guid.NewGuid());
            var changed = await UpdateStateAsync(connection, transaction, current, updated).ConfigureAwait(false);
            if (changed != 1) throw new InvalidOperationException("The pending recovery row changed during transcript commit.");
            RecoveryHooks.AfterStateUpdateBeforeCommit?.Invoke();
            if (RecoveryHooks.BeforeHistoryCommitAsync is { } beforeHistoryCommit)
                await beforeHistoryCommit(ct).ConfigureAwait(false);
            lease.DemandCurrent(this);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            RecoveryHooks.AfterHistoryCommit?.Invoke();
            if (RecoveryHooks.AfterHistoryCommitAsync is { } afterHistoryCommit)
                await afterHistoryCommit().ConfigureAwait(false);
            return new(RecoveryResultCode.Success, updated, true);
        }
        catch
        {
            await RecoveryTryRollbackAsync(transaction).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<RecoveryStoreMutation> RequestRecoveryDiscardAsync(RecoveryStoreLease lease, PendingRecording expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lease.DemandCurrent(this);
        await using var connection = CreateRecoveryConnection(lease.DatabaseIdentity.FinalPath, SqliteOpenMode.ReadWrite);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            await DemandRecoverySchemaAsync(connection, transaction, ct).ConfigureAwait(false);
            var current = await ReadDescriptorAsync(connection, transaction, expected.RecordingId, ct).ConfigureAwait(false);
            if (current is null || !ImmutableDescriptorEquals(current, expected))
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return new(RecoveryResultCode.Conflict, null);
            }
            if (current.State is RecoveryState.DiscardRequested or RecoveryState.SavedCleanupPending)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return new(RecoveryResultCode.Success, current);
            }
            if (current.Revision != expected.Revision || expected.State != RecoveryState.Pending)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return new(RecoveryResultCode.Conflict, null);
            }
            var updated = current.WithState(RecoveryState.DiscardRequested, Guid.NewGuid());
            if (await UpdateStateAsync(connection, transaction, current, updated).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("The pending recovery row changed during discard.");
            RecoveryHooks.AfterStateUpdateBeforeCommit?.Invoke();
            lease.DemandCurrent(this);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return new(RecoveryResultCode.Success, updated);
        }
        catch
        {
            await RecoveryTryRollbackAsync(transaction).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<RecoveryStoreMutation> RemoveCleanedRecoveryAsync(
        RecoveryStoreLease lease, PendingRecording expected, RecoveryCleanupEvidence evidence, CancellationToken ct)
    {
        if (!ReferenceEquals(evidence.Descriptor, expected) || evidence.Outcome is not (RecoveryCleanupOutcome.Deleted or RecoveryCleanupOutcome.VerifiedAbsent) ||
            expected.State is not (RecoveryState.DiscardRequested or RecoveryState.SavedCleanupPending))
            throw new InvalidOperationException("Cleanup evidence is not bound to the selected descriptor.");
        ct.ThrowIfCancellationRequested();
        lease.DemandCurrent(this);
        await using var connection = CreateRecoveryConnection(lease.DatabaseIdentity.FinalPath, SqliteOpenMode.ReadWrite);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            await DemandRecoverySchemaAsync(connection, transaction, ct).ConfigureAwait(false);
            var current = await ReadDescriptorAsync(connection, transaction, expected.RecordingId, ct).ConfigureAwait(false);
            if (current is null)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return new(RecoveryResultCode.Conflict, null);
            }
            if (!DescriptorEquals(current, expected))
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return new(RecoveryResultCode.Conflict, null);
            }
            await using var delete = CreateRecoveryCommand(connection, transaction,
                "DELETE FROM pending_recordings WHERE recording_id=$recording AND revision=$revision AND state=$state");
            delete.Parameters.AddWithValue("$recording", expected.RecordingId.ToString("D"));
            delete.Parameters.AddWithValue("$revision", expected.Revision.ToString("D"));
            delete.Parameters.AddWithValue("$state", StateText(expected.State));
            if (await delete.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("The cleanup recovery row changed before removal.");
            RecoveryHooks.AfterStateUpdateBeforeCommit?.Invoke();
            lease.DemandCurrent(this);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            RecoveryHooks.AfterRemovalCommit?.Invoke();
            return new(RecoveryResultCode.Success, null);
        }
        catch
        {
            await RecoveryTryRollbackAsync(transaction).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<bool> TranscriptExistsAsync(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        await using var command = CreateRecoveryCommand(connection, transaction, "SELECT EXISTS(SELECT 1 FROM transcripts WHERE typeof(id)='text' AND length(CAST(id AS BLOB))=length(CAST($id AS BLOB)) AND CAST(id AS BLOB)=CAST($id AS BLOB))");
        command.Parameters.AddWithValue("$id", id);
        return (long)(await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false))! != 0;
    }

    private static async Task<bool> TranscriptIsIdenticalAsync(SqliteConnection connection, SqliteTransaction transaction, TranscriptRecord transcript)
    {
        await using var command = CreateRecoveryCommand(connection, transaction, """
            SELECT EXISTS(SELECT 1 FROM transcripts
              WHERE typeof(id)='text' AND length(CAST(id AS BLOB))=length(CAST($id AS BLOB)) AND CAST(id AS BLOB)=CAST($id AS BLOB)
              AND typeof(text)='text' AND length(CAST(text AS BLOB))=length(CAST($text AS BLOB)) AND CAST(text AS BLOB)=CAST($text AS BLOB)
              AND typeof(created_utc)='text' AND length(CAST(created_utc AS BLOB))=length(CAST($created AS BLOB)) AND CAST(created_utc AS BLOB)=CAST($created AS BLOB)
              AND typeof(provider_id)='text' AND length(CAST(provider_id AS BLOB))=length(CAST($provider AS BLOB)) AND CAST(provider_id AS BLOB)=CAST($provider AS BLOB))
            """);
        command.Parameters.AddWithValue("$id", transcript.Id);
        command.Parameters.AddWithValue("$text", transcript.Text);
        command.Parameters.AddWithValue("$created", transcript.CreatedUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$provider", transcript.ProviderId);
        return (long)(await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false))! != 0;
    }

    private static async Task<int> UpdateStateAsync(SqliteConnection connection, SqliteTransaction transaction, PendingRecording current, PendingRecording updated)
    {
        await using var command = CreateRecoveryCommand(connection, transaction, """
            UPDATE pending_recordings SET state=$newState,revision=$newRevision
            WHERE recording_id=$recording AND revision=$oldRevision AND state=$oldState
            """);
        command.Parameters.AddWithValue("$newState", StateText(updated.State));
        command.Parameters.AddWithValue("$newRevision", updated.Revision.ToString("D"));
        command.Parameters.AddWithValue("$recording", current.RecordingId.ToString("D"));
        command.Parameters.AddWithValue("$oldRevision", current.Revision.ToString("D"));
        command.Parameters.AddWithValue("$oldState", StateText(current.State));
        return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<PendingRecording?> ReadDescriptorAsync(SqliteConnection connection, SqliteTransaction transaction, Guid recordingId, CancellationToken ct)
    {
        await using var command = CreateRecoveryCommand(connection, transaction, """
            SELECT
              CASE WHEN typeof(recording_id)='text' AND length(CAST(recording_id AS BLOB))<=36 THEN recording_id END,
              CASE WHEN typeof(descriptor_version)='integer' THEN descriptor_version END,
              CASE WHEN typeof(created_utc)='text' AND length(CAST(created_utc AS BLOB))<=28 THEN created_utc END,
              CASE WHEN typeof(reason)='text' AND length(CAST(reason AS BLOB))<=16 THEN reason END,
              CASE WHEN typeof(state)='text' AND length(CAST(state AS BLOB))<=21 THEN state END,
              CASE WHEN typeof(revision)='text' AND length(CAST(revision AS BLOB))<=36 THEN revision END,
              CASE WHEN typeof(wav_leaf)='text' AND length(CAST(wav_leaf AS BLOB))<=77 THEN wav_leaf END,
              CASE WHEN typeof(sessions_volume_hex)='text' AND length(CAST(sessions_volume_hex AS BLOB))<=16 THEN sessions_volume_hex END,
              CASE WHEN typeof(sessions_file_hex)='text' AND length(CAST(sessions_file_hex AS BLOB))<=16 THEN sessions_file_hex END,
              CASE WHEN typeof(database_volume_hex)='text' AND length(CAST(database_volume_hex AS BLOB))<=16 THEN database_volume_hex END,
              CASE WHEN typeof(database_file_hex)='text' AND length(CAST(database_file_hex AS BLOB))<=16 THEN database_file_hex END,
              CASE WHEN typeof(wav_volume_hex)='text' AND length(CAST(wav_volume_hex AS BLOB))<=16 THEN wav_volume_hex END,
              CASE WHEN typeof(wav_file_hex)='text' AND length(CAST(wav_file_hex AS BLOB))<=16 THEN wav_file_hex END,
              CASE WHEN typeof(accepted_samples)='integer' THEN accepted_samples END,
              CASE WHEN typeof(committed_samples)='integer' THEN committed_samples END,
              CASE WHEN typeof(wav_bytes)='integer' THEN wav_bytes END,
              CASE WHEN typeof(wav_sha256)='text' AND length(CAST(wav_sha256 AS BLOB))<=64 THEN wav_sha256 END,
              CASE WHEN typeof(provider_kind)='text' AND length(CAST(provider_kind AS BLOB))<=16 THEN provider_kind END,
              CASE WHEN typeof(provider_id)='text' AND length(CAST(provider_id AS BLOB))<=512 THEN provider_id END,
              CASE WHEN typeof(model_sha256)='text' AND length(CAST(model_sha256 AS BLOB))<=64 THEN model_sha256 END,
              CASE WHEN typeof(expected_model_bytes)='integer' THEN expected_model_bytes END,
              CASE WHEN typeof(requested_device)='integer' AND requested_device BETWEEN -1 AND 32 THEN requested_device END,
              CASE WHEN typeof(runtime_selection)='text' AND length(CAST(runtime_selection AS BLOB))<=64 THEN runtime_selection END,
              CASE WHEN typeof(profile)='text' AND length(CAST(profile AS BLOB))<=1024 THEN profile END,
              CASE WHEN typeof(vocabulary_json)='text' AND length(CAST(vocabulary_json AS BLOB))<=2097152 THEN vocabulary_json END
            FROM pending_recordings WHERE typeof(recording_id)='text'
              AND length(CAST(recording_id AS BLOB))=length(CAST($recording AS BLOB))
              AND CAST(recording_id AS BLOB)=CAST($recording AS BLOB) LIMIT 2
            """);
        command.Parameters.AddWithValue("$recording", recordingId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
        if (Enumerable.Range(0, 25).Any(reader.IsDBNull)) throw new InvalidDataException("The selected recovery descriptor exceeds storage bounds.");
        var descriptor = MaterializeDescriptor(reader);
        if (await reader.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidDataException("The selected recovery identity is not unique.");
        return descriptor;
    }

    private static PendingRecording MaterializeDescriptor(SqliteDataReader reader)
    {
        var recordingText = reader.GetString(0);
        var createdText = reader.GetString(2);
        var stateText = reader.GetString(4);
        var revisionText = reader.GetString(5);
        if (!TryCanonicalGuid(recordingText, out var recording) || reader.GetInt64(1) != 1 || reader.GetString(3) != "no_speech" ||
            !TryCreated(createdText, out var created) || !TryState(stateText, out var state) || !TryCanonicalGuid(revisionText, out var revision) ||
            !RecoveryValidation.TryHex(reader.GetString(7), out var sessionsVolume) || !RecoveryValidation.TryHex(reader.GetString(8), out var sessionsFile) ||
            !RecoveryValidation.TryHex(reader.GetString(9), out var databaseVolume) || !RecoveryValidation.TryHex(reader.GetString(10), out var databaseFile) ||
            !RecoveryValidation.TryHex(reader.GetString(11), out var wavVolume) || !RecoveryValidation.TryHex(reader.GetString(12), out var wavFile))
            throw new InvalidDataException("The selected recovery descriptor is malformed.");
        var provider = RecoveryProviderIdentity.Create(reader.GetString(17), reader.GetString(18), reader.GetString(19), reader.GetInt64(20), checked((int)reader.GetInt64(21)), reader.GetString(22));
        var profile = reader.GetString(23);
        var vocabularyJson = reader.GetString(24);
        var vocabulary = RecoveryVocabularyCodec.Decode(profile, vocabularyJson);
        return new(recording, 1, created, state, revision, reader.GetString(6), sessionsVolume, sessionsFile,
            databaseVolume, databaseFile, wavVolume, wavFile, reader.GetInt64(13), reader.GetInt64(14), reader.GetInt64(15),
            reader.GetString(16), provider, profile, vocabulary, vocabularyJson);
    }

    private static void BindDescriptor(SqliteCommand command, PendingRecording descriptor)
    {
        command.Parameters.AddWithValue("$recording", descriptor.RecordingId.ToString("D"));
        command.Parameters.AddWithValue("$created", descriptor.CreatedUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$revision", descriptor.Revision.ToString("D"));
        command.Parameters.AddWithValue("$leaf", descriptor.WavLeaf);
        command.Parameters.AddWithValue("$sessionsVolume", RecoveryValidation.Hex(descriptor.SessionsVolume));
        command.Parameters.AddWithValue("$sessionsFile", RecoveryValidation.Hex(descriptor.SessionsFile));
        command.Parameters.AddWithValue("$databaseVolume", RecoveryValidation.Hex(descriptor.DatabaseVolume));
        command.Parameters.AddWithValue("$databaseFile", RecoveryValidation.Hex(descriptor.DatabaseFile));
        command.Parameters.AddWithValue("$wavVolume", RecoveryValidation.Hex(descriptor.WavVolume));
        command.Parameters.AddWithValue("$wavFile", RecoveryValidation.Hex(descriptor.WavFile));
        command.Parameters.AddWithValue("$accepted", descriptor.AcceptedSamples);
        command.Parameters.AddWithValue("$committed", descriptor.CommittedSamples);
        command.Parameters.AddWithValue("$wavBytes", descriptor.WavBytes);
        command.Parameters.AddWithValue("$wavSha", descriptor.WavSha256);
        command.Parameters.AddWithValue("$kind", descriptor.Provider.Kind);
        command.Parameters.AddWithValue("$provider", descriptor.Provider.ProviderId);
        command.Parameters.AddWithValue("$modelSha", descriptor.Provider.ModelSha256);
        command.Parameters.AddWithValue("$modelBytes", descriptor.Provider.ExpectedModelBytes);
        command.Parameters.AddWithValue("$device", descriptor.Provider.RequestedDevice);
        command.Parameters.AddWithValue("$runtime", descriptor.Provider.RuntimeSelection);
        command.Parameters.AddWithValue("$profile", descriptor.Profile);
        command.Parameters.AddWithValue("$vocabulary", descriptor.VocabularyJson);
    }

    private static bool DescriptorEquals(PendingRecording left, PendingRecording right) =>
        ImmutableDescriptorEquals(left, right) && left.State == right.State && left.Revision == right.Revision;

    private static bool ImmutableDescriptorEquals(PendingRecording left, PendingRecording right) =>
        left.RecordingId == right.RecordingId && left.DescriptorVersion == right.DescriptorVersion && left.CreatedUtc == right.CreatedUtc && left.WavLeaf == right.WavLeaf &&
        left.SessionsVolume == right.SessionsVolume && left.SessionsFile == right.SessionsFile &&
        left.DatabaseVolume == right.DatabaseVolume && left.DatabaseFile == right.DatabaseFile && left.WavVolume == right.WavVolume && left.WavFile == right.WavFile &&
        left.AcceptedSamples == right.AcceptedSamples && left.CommittedSamples == right.CommittedSamples && left.WavBytes == right.WavBytes &&
        left.WavSha256 == right.WavSha256 && left.Provider == right.Provider && left.Profile == right.Profile && left.VocabularyJson == right.VocabularyJson;

    private static async Task DemandRecoverySchemaAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        await DemandSupportedHistoryRetentionSchemaAsync(connection, transaction, ct).ConfigureAwait(false);
        await using (var version = CreateRecoveryCommand(connection, transaction, "SELECT CASE WHEN typeof(value)='text' AND length(CAST(value AS BLOB))<=16 THEN value END FROM metadata WHERE key='schema_version' LIMIT 2"))
        await using (var reader = await version.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.IsDBNull(0) || reader.GetString(0) != "3" || await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidDataException("The recovery database schema version is unsupported.");
        }

        var tableEntries = new List<(string Name, string Type)>();
        await using (var inventory = CreateRecoveryCommand(connection, transaction, "SELECT CASE WHEN typeof(name)='text' AND length(CAST(name AS BLOB))<=1024 THEN name END,type FROM pragma_table_list WHERE schema='main' LIMIT 129"))
        await using (var reader = await inventory.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (tableEntries.Count == 128 || reader.IsDBNull(0) || reader.IsDBNull(1)) throw new InvalidDataException("The recovery schema inventory exceeds safety bounds.");
                tableEntries.Add((reader.GetString(0), reader.GetString(1)));
            }
        }
        foreach (var owned in new[] { "metadata", "transcripts", "pending_recordings" })
        {
            var matches = tableEntries.Where(entry => string.Equals(entry.Name, owned, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1 || matches[0].Name != owned || matches[0].Type != "table") throw new InvalidDataException("An owned recovery table is missing or aliased.");
        }

        var metadataColumns = new List<(string Name, string Type, long NotNull, long PrimaryKey, long Hidden)>();
        await using (var metadataInfo = CreateRecoveryCommand(connection, transaction, "SELECT CASE WHEN typeof(name)='text' AND length(CAST(name AS BLOB))<=1024 THEN name END,CASE WHEN typeof(type)='text' AND length(CAST(type AS BLOB))<=32 THEN upper(type) END,\"notnull\",pk,hidden FROM pragma_table_xinfo('metadata','main') LIMIT 65"))
        await using (var reader = await metadataInfo.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (metadataColumns.Count == 64 || reader.IsDBNull(0) || reader.IsDBNull(1)) throw new InvalidDataException("The metadata column inventory exceeds safety bounds.");
                metadataColumns.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
            }
        }
        if (metadataColumns.Count != 2 || metadataColumns[0] != ("key", "TEXT", 0L, 1L, 0L) || metadataColumns[1] != ("value", "TEXT", 1L, 0L, 0L))
            throw new InvalidDataException("The recovery metadata table is incompatible with schema 3.");

        var columns = new List<(string Name, string Type, long NotNull, long PrimaryKey, long Hidden)>();
        await using (var info = CreateRecoveryCommand(connection, transaction, "SELECT CASE WHEN typeof(name)='text' AND length(CAST(name AS BLOB))<=1024 THEN name END,CASE WHEN typeof(type)='text' AND length(CAST(type AS BLOB))<=32 THEN upper(type) END,\"notnull\",pk,hidden FROM pragma_table_xinfo('pending_recordings','main') LIMIT 65"))
        await using (var reader = await info.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (columns.Count == 64 || reader.IsDBNull(0) || reader.IsDBNull(1)) throw new InvalidDataException("The recovery column inventory exceeds safety bounds.");
                columns.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
            }
        }
        if (columns.Count != PendingColumns.Length || columns.Where((column, i) =>
                column.Name != PendingColumns[i] || column.Type != (i is 1 or 13 or 14 or 15 or 20 or 21 ? "INTEGER" : "TEXT") ||
                column.NotNull != 1 || column.PrimaryKey != (i == 0 ? 1 : 0) || column.Hidden != 0).Any())
            throw new InvalidDataException("The recovery table columns are incompatible with descriptor version 1.");

        await using (var trigger = CreateRecoveryCommand(connection, transaction, "SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE type='trigger' AND tbl_name IN ('pending_recordings','transcripts','metadata'))"))
        {
            if ((long)(await trigger.ExecuteScalarAsync(ct).ConfigureAwait(false))! != 0) throw new InvalidDataException("Recovery-owned tables may not have triggers.");
        }
        var foreignKeyRows = 0;
        foreach (var entry in tableEntries.Where(static entry => entry.Type == "table" && !entry.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)))
        {
            await using var foreignKey = CreateRecoveryCommand(connection, transaction,
                "SELECT CASE WHEN typeof(\"table\")='text' AND length(CAST(\"table\" AS BLOB))<=1024 THEN \"table\" END FROM pragma_foreign_key_list($table,'main') LIMIT 257");
            foreignKey.Parameters.AddWithValue("$table", entry.Name);
            await using var reader = await foreignKey.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var perTable = 0;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (++perTable > 256 || ++foreignKeyRows > 1024 || reader.IsDBNull(0))
                    throw new InvalidDataException("The recovery foreign-key inventory exceeds safety bounds.");
                if (string.Equals(entry.Name, "pending_recordings", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(reader.GetString(0), "pending_recordings", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Pending recovery metadata may not participate in foreign keys.");
            }
        }
    }

    private static SqliteConnection CreateRecoveryConnection(string path, SqliteOpenMode mode) => new(new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = mode,
        Pooling = false,
        DefaultTimeout = RecoveryCommandTimeoutSeconds,
    }.ToString());

    private static SqliteCommand CreateRecoveryCommand(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = RecoveryCommandTimeoutSeconds;
        command.CommandText = sql;
        return command;
    }

    private static async Task RecoveryTryRollbackAsync(SqliteTransaction transaction)
    {
        try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
    }

    private static string StateText(RecoveryState state) => state switch
    {
        RecoveryState.Pending => "pending",
        RecoveryState.DiscardRequested => "discard_requested",
        RecoveryState.SavedCleanupPending => "saved_cleanup_pending",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    private static bool TryState(string value, out RecoveryState state)
    {
        state = value switch
        {
            "pending" => RecoveryState.Pending,
            "discard_requested" => RecoveryState.DiscardRequested,
            "saved_cleanup_pending" => RecoveryState.SavedCleanupPending,
            _ => (RecoveryState)(-1),
        };
        return (int)state >= 0;
    }

    private static bool TryCanonicalGuid(string value, out Guid guid) =>
        Guid.TryParseExact(value, "D", out guid) && guid != Guid.Empty && value == guid.ToString("D");

    private static bool TryCreated(string value, out DateTimeOffset created)
    {
        created = default;
        return value.Length == 28 && DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out created) &&
            created.Offset == TimeSpan.Zero && value == created.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    }

    private static bool IsBoundedText(string value, int utf16, int utf8, bool allowEmpty)
    {
        try { RecoveryValidation.DemandText(value, nameof(value), utf16, utf8, allowEmpty); return true; } catch (ArgumentException) { return false; }
    }

    private static (bool HasCursor, long AfterRowId) ParseCursor(string? cursor)
    {
        if (cursor is null) return (false, 0);
        if (cursor.Length is < 4 or > 32 || cursor.Any(static c => c > 0x7f) || !cursor.StartsWith("v1:", StringComparison.Ordinal) ||
            !long.TryParse(cursor.AsSpan(3), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var rowId) || cursor != FormatCursor(rowId))
            throw new ArgumentException("The recovery cursor is invalid.", nameof(cursor));
        return (true, rowId);
    }

    private static string FormatCursor(long rowId) => $"v1:{rowId.ToString(CultureInfo.InvariantCulture)}";
}
