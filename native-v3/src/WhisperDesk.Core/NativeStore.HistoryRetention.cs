using Microsoft.Data.Sqlite;
using System.Runtime.ExceptionServices;
using System.Text;

namespace WhisperDesk.Core;

internal sealed record HistoryRetentionLimits(
    int MaxScannedRows = 100_000,
    int MaxCandidates = 10_000,
    int MaxIdUtf16Units = 512,
    int MaxTimestampUtf16Units = 40,
    int MaxIdUtf8Bytes = 2_048,
    int MaxTimestampUtf8Bytes = 80,
    int MaxCandidatePayloadBytes = 4 * 1024 * 1024)
{
    internal static HistoryRetentionLimits Production { get; } = new();
}

internal sealed class HistoryRetentionTestHooks
{
    internal Func<CancellationToken, Task>? AfterPreviewSnapshotCaptured { get; init; }
    internal Func<int, CancellationToken, Task>? AfterDeletion { get; init; }
    internal Func<CancellationToken, Task>? BeforeCommitDecision { get; init; }
    internal Func<CancellationToken, Task>? AfterCommitDecision { get; init; }
    internal Func<Func<Task>, Task>? CommitSettlement { get; init; }
}

public sealed partial class NativeStore
{
    private const int HistoryRetentionCommandTimeoutSeconds = 5;
    private const int MaxSchemaEntries = 128;
    private const int MaxSchemaNameUtf8Bytes = 1_024;
    private const int MaxSchemaNameUtf16Units = 256;
    private const int MaxForeignKeysPerEntry = 256;
    private const int MaxAggregateForeignKeys = 1_024;
    private const int MaxTranscriptColumns = 16;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal HistoryRetentionLimits HistoryRetentionLimits { get; set; } = HistoryRetentionLimits.Production;
    internal HistoryRetentionTestHooks HistoryRetentionHooks { get; set; } = new();

    public async Task<HistoryRetentionPreview> PreviewHistoryRetentionAsync(
        HistoryRetentionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Policy.Days is null)
            return new(request, HistoryRetentionPreviewStatus.PreserveForever, 0, 0, 0, true);

        ct.ThrowIfCancellationRequested();
        using var guard = AcquireHistoryRetentionGuard(expectedIdentity: null);
        ct.ThrowIfCancellationRequested();
        await using var connection = CreateHistoryRetentionConnection(guard.Identity.FinalPath, SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        DemandSameGuardIdentity(guard, expectedIdentity: null);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await DemandSupportedHistoryRetentionSchemaAsync(connection, transaction, ct).ConfigureAwait(false);

        var limits = HistoryRetentionLimits;
        var candidates = new List<HistoryRetentionCandidate>(Math.Min(limits.MaxCandidates, 256));
        var scannedRows = 0;
        var unusableRows = 0;
        var candidatePayloadBytes = 0;
        var exceeded = false;

        await using (var command = CreateCommand(connection, transaction, """
            SELECT
                CASE WHEN typeof(id)='text' AND length(CAST(id AS BLOB)) <= $maxIdBytes THEN CAST(id AS BLOB) END,
                CASE WHEN typeof(created_utc)='text' AND length(CAST(created_utc AS BLOB)) <= $maxTimestampBytes THEN CAST(created_utc AS BLOB) END
            FROM transcripts
            LIMIT $scanLimit
            """))
        {
            command.Parameters.AddWithValue("$maxIdBytes", limits.MaxIdUtf8Bytes);
            command.Parameters.AddWithValue("$maxTimestampBytes", limits.MaxTimestampUtf8Bytes);
            command.Parameters.AddWithValue("$scanLimit", checked(limits.MaxScannedRows + 1));
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                scannedRows++;
                if (scannedRows > limits.MaxScannedRows)
                {
                    exceeded = true;
                    break;
                }

                string? id = null;
                string? rawTimestamp = null;
                try
                {
                    if (!reader.IsDBNull(0)) id = StrictUtf8.GetString(reader.GetFieldValue<byte[]>(0));
                    if (!reader.IsDBNull(1)) rawTimestamp = StrictUtf8.GetString(reader.GetFieldValue<byte[]>(1));
                }
                catch (DecoderFallbackException)
                {
                    unusableRows++;
                    continue;
                }
                if (string.IsNullOrEmpty(id) || id.Length > limits.MaxIdUtf16Units ||
                    rawTimestamp is null || rawTimestamp.Length > limits.MaxTimestampUtf16Units ||
                    !HistoryRetentionTimestamp.TryParseUtcTicks(rawTimestamp, out var parsedUtcTicks))
                {
                    unusableRows++;
                    continue;
                }

                if (parsedUtcTicks >= request.CutoffUtc!.Value.UtcTicks) continue;
                if (candidates.Count == limits.MaxCandidates)
                {
                    exceeded = true;
                    break;
                }

                int nextPayloadBytes;
                try
                {
                    nextPayloadBytes = checked(candidatePayloadBytes + checked(2 * checked(id.Length + rawTimestamp.Length)));
                }
                catch (OverflowException)
                {
                    exceeded = true;
                    break;
                }
                if (nextPayloadBytes > limits.MaxCandidatePayloadBytes)
                {
                    exceeded = true;
                    break;
                }

                candidatePayloadBytes = nextPayloadBytes;
                candidates.Add(new(id, rawTimestamp, parsedUtcTicks));
            }
        }

        if (HistoryRetentionHooks.AfterPreviewSnapshotCaptured is { } afterSnapshot)
            await afterSnapshot(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

        if (exceeded)
            return new(request, HistoryRetentionPreviewStatus.LimitExceeded, scannedRows, null, unusableRows, false);

        var frozenCandidates = candidates.ToArray();
        return new(
            request,
            HistoryRetentionPreviewStatus.Ready,
            scannedRows,
            frozenCandidates.Length,
            unusableRows,
            true,
            this,
            guard.Identity,
            frozenCandidates);
    }

    public async Task<HistoryRetentionApplyResult> ApplyHistoryRetentionAsync(
        HistoryRetentionPreview preview,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.Status != HistoryRetentionPreviewStatus.Ready)
            return Refused(HistoryRetentionRefusal.PreviewNotReady);
        if (!ReferenceEquals(preview.IssuingStore, this))
            return Refused(HistoryRetentionRefusal.WrongStore);
        if (!preview.TryConsume())
            return Refused(HistoryRetentionRefusal.AlreadyConsumed);

        ct.ThrowIfCancellationRequested();
        if (preview.FileIdentity is not { } expectedIdentity || preview.CopyCandidatesForApply() is not { } candidates)
            return Refused(HistoryRetentionRefusal.DatabaseChanged);

        HistoryRetentionDatabaseGuard guard;
        try
        {
            guard = AcquireHistoryRetentionGuard(expectedIdentity);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return Refused(HistoryRetentionRefusal.DatabaseChanged);
        }

        using (guard)
        {
            ct.ThrowIfCancellationRequested();
            await using var connection = CreateHistoryRetentionConnection(guard.Identity.FinalPath, SqliteOpenMode.ReadWrite);
            try
            {
                await connection.OpenAsync(ct).ConfigureAwait(false);
                DemandSameGuardIdentity(guard, expectedIdentity);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return Refused(HistoryRetentionRefusal.DatabaseChanged);
            }

            ct.ThrowIfCancellationRequested();
            await using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                try
                {
                    await DemandSupportedHistoryRetentionSchemaAsync(connection, transaction, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    return await RollbackThenRefuseOrUnknownAsync(
                        transaction,
                        HistoryRetentionRefusal.UnsupportedDatabase).ConfigureAwait(false);
                }

                var deletedRows = 0;
                var missingRows = 0;
                var changedRows = 0;
                await using var inspect = CreateCommand(connection, transaction, """
                    SELECT
                        EXISTS(SELECT 1 FROM transcripts WHERE id COLLATE BINARY = $id COLLATE BINARY),
                        EXISTS(SELECT 1 FROM transcripts
                               WHERE id COLLATE BINARY = $id COLLATE BINARY
                                 AND created_utc COLLATE BINARY = $created COLLATE BINARY)
                    """);
                var inspectId = inspect.Parameters.Add("$id", SqliteType.Text);
                var inspectCreated = inspect.Parameters.Add("$created", SqliteType.Text);
                await using var delete = CreateCommand(connection, transaction, """
                    DELETE FROM transcripts
                    WHERE id COLLATE BINARY = $id COLLATE BINARY
                      AND created_utc COLLATE BINARY = $originalCreatedUtc COLLATE BINARY
                    """);
                var deleteId = delete.Parameters.Add("$id", SqliteType.Text);
                var deleteCreated = delete.Parameters.Add("$originalCreatedUtc", SqliteType.Text);
                foreach (var candidate in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    inspectId.Value = candidate.Id;
                    inspectCreated.Value = candidate.RawCreatedUtc;
                    bool idExists;
                    bool exactExists;
                    await using (var state = await inspect.ExecuteReaderAsync(ct).ConfigureAwait(false))
                    {
                        if (!await state.ReadAsync(ct).ConfigureAwait(false))
                            throw new InvalidOperationException("Candidate state inspection returned no result.");
                        idExists = state.GetInt64(0) != 0;
                        exactExists = state.GetInt64(1) != 0;
                    }

                    if (!idExists)
                    {
                        missingRows++;
                        continue;
                    }
                    if (!exactExists)
                    {
                        changedRows++;
                        continue;
                    }

                    deleteId.Value = candidate.Id;
                    deleteCreated.Value = candidate.RawCreatedUtc;
                    var affected = await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    if (affected != 1)
                        throw new InvalidOperationException("An exact retention candidate did not delete exactly one row.");
                    deletedRows++;
                    if (HistoryRetentionHooks.AfterDeletion is { } afterDeletion)
                        await afterDeletion(deletedRows, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }

                if (deletedRows + missingRows + changedRows != candidates.Length)
                    throw new InvalidOperationException("Retention candidate outcome counts are inconsistent.");

                try
                {
                    DemandSameGuardIdentity(guard, expectedIdentity);
                }
                catch
                {
                    return await RollbackThenRefuseOrUnknownAsync(
                        transaction,
                        HistoryRetentionRefusal.DatabaseChanged).ConfigureAwait(false);
                }

                if (HistoryRetentionHooks.BeforeCommitDecision is { } beforeCommit)
                    await beforeCommit(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                var commitDecisionEntered = true;
                try
                {
                    if (HistoryRetentionHooks.AfterCommitDecision is { } afterDecision)
                        await afterDecision(CancellationToken.None).ConfigureAwait(false);
                    Func<Task> commit = () => transaction.CommitAsync(CancellationToken.None);
                    if (HistoryRetentionHooks.CommitSettlement is { } settleCommit)
                        await settleCommit(commit).ConfigureAwait(false);
                    else
                        await commit().ConfigureAwait(false);
                }
                catch when (commitDecisionEntered)
                {
                    return OutcomeUnknown();
                }

                return new(
                    HistoryRetentionApplyStatus.Committed,
                    HistoryRetentionRefusal.None,
                    deletedRows,
                    missingRows,
                    changedRows);
            }
            catch (Exception error)
            {
                if (!await TryRollbackAsync(transaction).ConfigureAwait(false))
                    return OutcomeUnknown();
                ExceptionDispatchInfo.Capture(error).Throw();
                throw;
            }
        }
    }

    private static HistoryRetentionApplyResult Refused(HistoryRetentionRefusal refusal) => new(
        HistoryRetentionApplyStatus.Refused,
        refusal,
        null,
        null,
        null);

    private static HistoryRetentionApplyResult OutcomeUnknown() => new(
        HistoryRetentionApplyStatus.OutcomeUnknown,
        HistoryRetentionRefusal.None,
        null,
        null,
        null);

    private static async Task<HistoryRetentionApplyResult> RollbackThenRefuseOrUnknownAsync(
        SqliteTransaction transaction,
        HistoryRetentionRefusal refusal) =>
        await TryRollbackAsync(transaction).ConfigureAwait(false) ? Refused(refusal) : OutcomeUnknown();

    private static async Task<bool> TryRollbackAsync(SqliteTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private HistoryRetentionDatabaseGuard AcquireHistoryRetentionGuard(CaptureHandleIdentity? expectedIdentity)
    {
        var stream = new FileStream(_databasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            var guard = new HistoryRetentionDatabaseGuard(stream, CaptureHandleIdentityReader.Read(stream.SafeFileHandle));
            DemandSameGuardIdentity(guard, expectedIdentity);
            return guard;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private void DemandSameGuardIdentity(HistoryRetentionDatabaseGuard guard, CaptureHandleIdentity? expectedIdentity)
    {
        var heldIdentity = CaptureHandleIdentityReader.Read(guard.Stream.SafeFileHandle);
        if (!heldIdentity.IsSameFile(guard.Identity) ||
            !string.Equals(Path.GetFullPath(heldIdentity.FinalPath), Path.GetFullPath(guard.Identity.FinalPath), StringComparison.OrdinalIgnoreCase) ||
            (heldIdentity.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidOperationException("The native database handle identity changed; no history was deleted.");

        var physical = PhysicalFileIdentity.ResolveExistingFile(_databasePath);
        if (physical.NumberOfLinks != 1 ||
            physical.VolumeSerialNumber != heldIdentity.VolumeSerialNumber ||
            physical.FileIndex != heldIdentity.FileIndex ||
            !string.Equals(Path.GetFullPath(_databasePath), Path.GetFullPath(heldIdentity.FinalPath), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(physical.FinalPath), Path.GetFullPath(heldIdentity.FinalPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The native database path is aliased or no longer identifies the held file; no history was deleted.");

        if (expectedIdentity is { } expected &&
            (!heldIdentity.IsSameFile(expected) ||
             !string.Equals(Path.GetFullPath(heldIdentity.FinalPath), Path.GetFullPath(expected.FinalPath), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The native database was replaced after preview; no history was deleted.");
    }

    private static SqliteConnection CreateHistoryRetentionConnection(string path, SqliteOpenMode mode) => new(
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = HistoryRetentionCommandTimeoutSeconds
        }.ToString());

    private static SqliteCommand CreateCommand(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = HistoryRetentionCommandTimeoutSeconds;
        command.CommandText = sql;
        return command;
    }

    private static async Task DemandSupportedHistoryRetentionSchemaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using (var encoding = CreateCommand(connection, transaction, "PRAGMA encoding"))
        await using (var reader = await encoding.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.IsDBNull(0) ||
                !string.Equals(reader.GetString(0), "UTF-8", StringComparison.OrdinalIgnoreCase) ||
                await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException("Only UTF-8 native databases support bounded history retention.");
        }

        var entries = new List<(string Name, string Type)>();
        await using (var command = CreateCommand(connection, transaction, """
            SELECT CASE
                     WHEN typeof(name)='text' AND length(CAST(name AS BLOB)) <= 1024 THEN name
                   END,
                   type
            FROM pragma_table_list
            WHERE schema='main'
            LIMIT 129
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (entries.Count == MaxSchemaEntries || reader.IsDBNull(0) || reader.IsDBNull(1))
                    throw new InvalidOperationException("The native database schema inventory exceeds retention safety bounds.");
                var name = reader.GetString(0);
                var type = reader.GetString(1);
                if (name.Length > MaxSchemaNameUtf16Units ||
                    type is not ("table" or "view" or "virtual" or "shadow"))
                    throw new InvalidOperationException("The native database schema inventory is unsupported for retention.");
                entries.Add((name, type));
            }
        }

        var transcriptEntries = entries.Where(static entry =>
            string.Equals(entry.Name, "transcripts", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (transcriptEntries.Length != 1 || transcriptEntries[0].Type != "table")
            throw new InvalidOperationException("The native transcript store is not an ordinary table.");

        var aggregateForeignKeys = 0;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Type == "view") continue;
            await using var foreignKeys = CreateCommand(connection, transaction, """
                SELECT ("table" = 'transcripts' COLLATE NOCASE)
                FROM pragma_foreign_key_list($table, 'main')
                LIMIT 257
                """);
            foreignKeys.Parameters.AddWithValue("$table", entry.Name);
            await using var reader = await foreignKeys.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var entryForeignKeys = 0;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                entryForeignKeys++;
                aggregateForeignKeys++;
                if (entryForeignKeys > MaxForeignKeysPerEntry || aggregateForeignKeys > MaxAggregateForeignKeys)
                    throw new InvalidOperationException("The native database foreign-key inventory exceeds retention safety bounds.");
                if (reader.GetInt64(0) != 0)
                    throw new InvalidOperationException("A table has an inbound foreign key to transcripts.");
            }
        }

        await using (var trigger = CreateCommand(connection, transaction, """
            SELECT EXISTS(
                SELECT 1 FROM sqlite_schema
                WHERE type='trigger' AND tbl_name='transcripts' COLLATE NOCASE
                LIMIT 1)
            """))
        {
            if ((long)(await trigger.ExecuteScalarAsync(ct).ConfigureAwait(false))! != 0)
                throw new InvalidOperationException("The transcript table has triggers and is unsupported for retention.");
        }

        var columns = new List<(string Name, bool TypeIsText, long NotNull, long PrimaryKey, long Hidden)>();
        await using (var command = CreateCommand(connection, transaction, """
            SELECT CASE
                     WHEN typeof(name)='text' AND length(CAST(name AS BLOB)) <= 1024 THEN name
                   END,
                   CASE
                     WHEN typeof(type)='text' AND length(CAST(type AS BLOB)) <= 32
                       THEN (type = 'TEXT' COLLATE NOCASE)
                   END,
                   "notnull", pk, hidden
            FROM pragma_table_xinfo('transcripts', 'main')
            LIMIT 17
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (columns.Count == MaxTranscriptColumns || reader.IsDBNull(0) || reader.IsDBNull(1))
                    throw new InvalidOperationException("The transcript column inventory exceeds retention safety bounds.");
                var name = reader.GetString(0);
                if (name.Length > MaxSchemaNameUtf16Units)
                    throw new InvalidOperationException("The transcript column inventory is unsupported for retention.");
                columns.Add((name, reader.GetInt64(1) != 0, reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
            }
        }

        var expectedColumns = new[]
        {
            (Name: "id", NotNull: 0L, PrimaryKey: 1L),
            (Name: "text", NotNull: 1L, PrimaryKey: 0L),
            (Name: "created_utc", NotNull: 1L, PrimaryKey: 0L),
            (Name: "provider_id", NotNull: 1L, PrimaryKey: 0L)
        };
        if (columns.Count != expectedColumns.Length || columns.Where((column, index) =>
                !string.Equals(column.Name, expectedColumns[index].Name, StringComparison.OrdinalIgnoreCase) ||
                !column.TypeIsText ||
                column.NotNull != expectedColumns[index].NotNull ||
                column.PrimaryKey != expectedColumns[index].PrimaryKey ||
                column.Hidden != 0).Any())
            throw new InvalidOperationException("The transcript table columns are incompatible with native schema 2 or 3.");

        await using var versionCommand = CreateCommand(connection, transaction, """
            SELECT CASE
                     WHEN typeof(value)='text' AND length(CAST(value AS BLOB)) <= 16 THEN value
                   END
            FROM metadata
            WHERE key='schema_version'
            LIMIT 2
            """);
        await using var versionReader = await versionCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await versionReader.ReadAsync(ct).ConfigureAwait(false) || versionReader.IsDBNull(0) ||
            versionReader.GetString(0) is not ("2" or "3") ||
            await versionReader.ReadAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException("The native database schema version is unsupported for retention.");
    }

    private sealed class HistoryRetentionDatabaseGuard : IDisposable
    {
        internal HistoryRetentionDatabaseGuard(FileStream stream, CaptureHandleIdentity identity)
        {
            Stream = stream;
            Identity = identity;
        }

        internal FileStream Stream { get; }
        internal CaptureHandleIdentity Identity { get; }

        public void Dispose() => Stream.Dispose();
    }
}
