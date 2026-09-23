using Microsoft.Data.Sqlite;
using System.Runtime.InteropServices;
using System.Text;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class HistoryRetentionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WhisperDeskHistoryRetentionTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void PoliciesDefaultToPreserveForeverAndValidateDayBounds()
    {
        Assert.Null(HistoryRetentionPolicy.PreserveForever.Days);
        Assert.Equal(1, HistoryRetentionPolicy.KeepDays(1).Days);
        Assert.Equal(36_500, HistoryRetentionPolicy.KeepDays(36_500).Days);
        Assert.Throws<ArgumentOutOfRangeException>(() => HistoryRetentionPolicy.KeepDays(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => HistoryRetentionPolicy.KeepDays(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => HistoryRetentionPolicy.KeepDays(36_501));
    }

    [Fact]
    public void RequestNormalizesEvaluationInstantAndFreezesElapsedDayCutoff()
    {
        var request = HistoryRetentionRequest.Create(
            HistoryRetentionPolicy.KeepDays(2),
            new DateTimeOffset(2026, 4, 6, 1, 30, 0, TimeSpan.FromHours(-4)));

        Assert.Equal(new DateTimeOffset(2026, 4, 6, 5, 30, 0, TimeSpan.Zero), request.EvaluatedAtUtc);
        Assert.Equal(new DateTimeOffset(2026, 4, 4, 5, 30, 0, TimeSpan.Zero), request.CutoffUtc);
        Assert.Null(HistoryRetentionRequest.Create(
            HistoryRetentionPolicy.PreserveForever,
            DateTimeOffset.UnixEpoch).CutoffUtc);
        Assert.Throws<ArgumentNullException>(() => HistoryRetentionRequest.Create(null!, DateTimeOffset.UnixEpoch));
        Assert.Throws<ArgumentOutOfRangeException>(() => HistoryRetentionRequest.Create(
            HistoryRetentionPolicy.KeepDays(1),
            DateTimeOffset.MinValue));
    }

    [Theory]
    [InlineData("2025-01-02T03:04:05Z", 638713838450000000L)]
    [InlineData("2025-01-02T03:04:05+00:00", 638713838450000000L)]
    [InlineData("2025-01-01T22:04:05-05:00", 638713838450000000L)]
    [InlineData("2025-01-02T08:34:05+05:30", 638713838450000000L)]
    [InlineData("2025-01-02T03:04:05.0000001Z", 638713838450000001L)]
    [InlineData("2025-01-02T03:04:05.1234567+00:00", 638713838451234567L)]
    public void ParserAcceptsOnlyExplicitInvariantIsoAndPreservesHundredNanoseconds(string raw, long expectedUtcTicks)
    {
        Assert.True(HistoryRetentionTimestamp.TryParseUtcTicks(raw, out var actual));
        Assert.Equal(expectedUtcTicks, actual);
    }

    [Theory]
    [InlineData("")]
    [InlineData("2025-01-02T03:04:05")]
    [InlineData("2025-01-02 03:04:05Z")]
    [InlineData("2025-01-02T03:04:05z")]
    [InlineData(" 2025-01-02T03:04:05Z")]
    [InlineData("2025-01-02T03:04:05Z ")]
    [InlineData("2025-01-02T03:04:05.12345678Z")]
    [InlineData("2025-01-02T03:04:05.Z")]
    [InlineData("2025-02-29T03:04:05Z")]
    [InlineData("2024-01-02T03:04:60Z")]
    [InlineData("2025-01-02T03:04:05+14:01")]
    [InlineData("01/02/2025 03:04:05 +00:00")]
    [InlineData("2025-01-02T03:04:05Zextra")]
    public void ParserRejectsMalformedOrNonExplicitMetadata(string raw)
    {
        Assert.False(HistoryRetentionTimestamp.TryParseUtcTicks(raw, out _));
    }

    [Fact]
    public async Task PreserveForeverReturnsCompleteZeroPreviewWithoutOpeningDatabase()
    {
        var paths = new AppPaths(_root);
        var store = new NativeStore(paths);
        var request = HistoryRetentionRequest.Create(HistoryRetentionPolicy.PreserveForever, DateTimeOffset.UnixEpoch);

        var preview = await store.PreviewHistoryRetentionAsync(request);

        Assert.Equal(HistoryRetentionPreviewStatus.PreserveForever, preview.Status);
        Assert.Equal(0, preview.ScannedRows);
        Assert.Equal(0, preview.CandidateCount);
        Assert.Equal(0, preview.PreservedUnusableMetadataRows);
        Assert.True(preview.CountsComplete);
        Assert.False(File.Exists(paths.Database));
    }

    [Fact]
    public async Task PreviewUsesStrictUtcInstantPredicateAndPreservesUnusableMetadataWithoutReadingText()
    {
        var (paths, store) = await CreateStoreAsync();
        var cutoff = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero).AddTicks(1);
        await InsertRawAsync(paths,
            ("old-z", new byte[1_000_000], "2025-01-02T03:04:05Z"),
            ("equal-offset", "content", "2025-01-01T22:04:05.0000001-05:00"),
            ("after", "content", "2025-01-02T03:04:05.0000002Z"),
            ("malformed", "content", "2025-01-02 03:04:05Z"),
            ("missing-zone", "content", "2025-01-01T00:00:00"),
            ("historical-id", "content", "2024-12-01T00:00:00+00:00"));
        var request = HistoryRetentionRequest.Create(HistoryRetentionPolicy.KeepDays(1), cutoff.AddDays(1));

        var preview = await store.PreviewHistoryRetentionAsync(request);

        Assert.Equal(HistoryRetentionPreviewStatus.Ready, preview.Status);
        Assert.Equal(6, preview.ScannedRows);
        Assert.Equal(2, preview.CandidateCount);
        Assert.Equal(2, preview.PreservedUnusableMetadataRows);
        Assert.True(preview.CountsComplete);
        Assert.Equal(cutoff, preview.Request.CutoffUtc);
    }

    [Fact]
    public async Task PreviewFreezesSnapshotAndDoesNotAddRowsWrittenAfterCapture()
    {
        var (paths, store) = await CreateStoreAsync();
        await EnableWalAsync(paths);
        await InsertRawAsync(paths, ("before", "content", "2020-01-01T00:00:00Z"));
        store.HistoryRetentionHooks = new()
        {
            AfterPreviewSnapshotCaptured = _ => InsertRawAsync(paths, ("after", "content", "2019-01-01T00:00:00Z"))
        };

        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());

        Assert.Equal(1, preview.ScannedRows);
        Assert.Equal(1, preview.CandidateCount);
        Assert.Equal(2L, await ScalarAsync<long>(paths, "SELECT count(*) FROM transcripts"));
    }

    [Fact]
    public void ProductionPreviewLimitsArePinned()
    {
        Assert.Equal(100_000, HistoryRetentionLimits.Production.MaxScannedRows);
        Assert.Equal(10_000, HistoryRetentionLimits.Production.MaxCandidates);
        Assert.Equal(512, HistoryRetentionLimits.Production.MaxIdUtf16Units);
        Assert.Equal(40, HistoryRetentionLimits.Production.MaxTimestampUtf16Units);
        Assert.Equal(2_048, HistoryRetentionLimits.Production.MaxIdUtf8Bytes);
        Assert.Equal(80, HistoryRetentionLimits.Production.MaxTimestampUtf8Bytes);
        Assert.Equal(4 * 1024 * 1024, HistoryRetentionLimits.Production.MaxCandidatePayloadBytes);
    }

    [Fact]
    public async Task ScanLimitPlusOneDiscardsCandidatesAndReturnsIncompleteLimitPreview()
    {
        var (paths, store) = await CreateStoreAsync(new(MaxScannedRows: 2));
        await InsertRawAsync(paths,
            ("a", "content", "2020-01-01T00:00:00Z"),
            ("b", "content", "2020-01-01T00:00:00Z"),
            ("c", "content", "2020-01-01T00:00:00Z"));

        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());

        AssertLimitExceeded(preview, expectedScannedRows: 3);
    }

    [Fact]
    public async Task CandidateLimitPlusOneDiscardsCandidatesAndReturnsIncompleteLimitPreview()
    {
        var (paths, store) = await CreateStoreAsync(new(MaxCandidates: 1));
        await InsertRawAsync(paths,
            ("a", "content", "2020-01-01T00:00:00Z"),
            ("b", "content", "2020-01-01T00:00:00Z"));

        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());

        AssertLimitExceeded(preview, expectedScannedRows: 2);
    }

    [Fact]
    public async Task PayloadLimitPlusOneDiscardsCandidatesAndReturnsIncompleteLimitPreview()
    {
        const string timestamp = "2020-01-01T00:00:00Z";
        var exactPayload = 2 * ("abc".Length + timestamp.Length);
        var (paths, store) = await CreateStoreAsync(new(MaxCandidatePayloadBytes: exactPayload - 1));
        await InsertRawAsync(paths, ("abc", "content", timestamp));

        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());

        AssertLimitExceeded(preview, expectedScannedRows: 1);
    }

    [Fact]
    public async Task ExactCandidateAndPayloadLimitsRemainActionable()
    {
        const string timestamp = "2020-01-01T00:00:00Z";
        var exactPayload = 2 * ("abc".Length + timestamp.Length);
        var (paths, store) = await CreateStoreAsync(new(MaxCandidates: 1, MaxCandidatePayloadBytes: exactPayload));
        await InsertRawAsync(paths, ("abc", "content", timestamp));

        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());

        Assert.Equal(HistoryRetentionPreviewStatus.Ready, preview.Status);
        Assert.Equal(1, preview.CandidateCount);
        Assert.True(preview.CountsComplete);
    }

    [Fact]
    public async Task OversizedUtf16AndProjectionMetadataArePreservedAsUnusable()
    {
        var (paths, store) = await CreateStoreAsync(new(
            MaxIdUtf16Units: 3,
            MaxTimestampUtf16Units: 20,
            MaxIdUtf8Bytes: 8,
            MaxTimestampUtf8Bytes: 40));
        await InsertRawAsync(paths,
            ("four", "content", "2020-01-01T00:00:00Z"),
            ("\u20ac\u20ac\u20ac", "content", "2020-01-01T00:00:00Z"),
            ("ok", "content", "2020-01-01T00:00:00.0Z"),
            (null, "content", "2020-01-01T00:00:00Z"),
            (Array.Empty<byte>(), "content", "2020-01-01T00:00:00Z"),
            ("", "content", "2020-01-01T00:00:00Z"),
            ("bd", "content", new byte[] { 1, 2, 3 }));

        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());

        Assert.Equal(7, preview.ScannedRows);
        Assert.Equal(0, preview.CandidateCount);
        Assert.Equal(7, preview.PreservedUnusableMetadataRows);
        Assert.True(preview.CountsComplete);
    }

    [Fact]
    public async Task ApplyRefusesNonReadyPreviewWithoutOpeningDatabase()
    {
        var paths = new AppPaths(_root);
        var store = new NativeStore(paths);
        var preview = await store.PreviewHistoryRetentionAsync(HistoryRetentionRequest.Create(
            HistoryRetentionPolicy.PreserveForever,
            DateTimeOffset.UnixEpoch));

        var result = await store.ApplyHistoryRetentionAsync(preview);

        AssertRefused(result, HistoryRetentionRefusal.PreviewNotReady);
        Assert.False(File.Exists(paths.Database));
    }

    [Fact]
    public async Task ReadyZeroCandidatePreviewCommitsNoOpAndIsSingleUse()
    {
        var (_, store) = await CreateStoreAsync();
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());

        var first = await store.ApplyHistoryRetentionAsync(preview);
        var second = await store.ApplyHistoryRetentionAsync(preview);

        AssertCommitted(first, deleted: 0, missing: 0, changed: 0);
        AssertRefused(second, HistoryRetentionRefusal.AlreadyConsumed);
    }

    [Fact]
    public async Task ForeignStoreCannotUseOrConsumePreview()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        var foreign = new NativeStore(paths);

        AssertRefused(await foreign.ApplyHistoryRetentionAsync(preview), HistoryRetentionRefusal.WrongStore);
        AssertCommitted(await store.ApplyHistoryRetentionAsync(preview), deleted: 1, missing: 0, changed: 0);
    }

    [Fact]
    public async Task ConcurrentApplyConsumesPreviewExactlyOnce()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());

        var results = await Task.WhenAll(
            store.ApplyHistoryRetentionAsync(preview),
            store.ApplyHistoryRetentionAsync(preview));

        Assert.Single(results, result => result.Status == HistoryRetentionApplyStatus.Committed);
        Assert.Single(results, result => result.Refusal == HistoryRetentionRefusal.AlreadyConsumed);
        Assert.Equal(0L, await ScalarAsync<long>(paths, "SELECT count(*) FROM transcripts"));
    }

    [Fact]
    public async Task ApplyDeletesOnlyFrozenExactCandidatesAndReportsMissingAndChanged()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths,
            ("delete", "delete-content", "2020-01-01T00:00:00Z"),
            ("missing", "missing-content", "2020-01-01T00:00:00Z"),
            ("changed", "changed-content", "2020-01-01T00:00:00Z"),
            ("equivalent", "equivalent-content", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        await ExecuteSqlAsync(paths, """
            DELETE FROM transcripts WHERE id='missing';
            UPDATE transcripts SET created_utc='2026-01-01T00:00:00Z' WHERE id='changed';
            UPDATE transcripts SET created_utc='2020-01-01T00:00:00+00:00' WHERE id='equivalent';
            INSERT INTO transcripts VALUES('new-recent','recent','2026-01-01T00:00:00Z','synthetic');
            INSERT INTO transcripts VALUES('new-old','old','2010-01-01T00:00:00Z','synthetic');
            """);

        var result = await store.ApplyHistoryRetentionAsync(preview);

        AssertCommitted(result, deleted: 1, missing: 1, changed: 2);
        Assert.Equal(
            ["changed", "equivalent", "new-old", "new-recent"],
            await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task SameIdAndSameTimestampReuseIsDeletedAsDocumentedAbaLimitation()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("reused", "original", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        await ExecuteSqlAsync(paths, """
            DELETE FROM transcripts WHERE id='reused';
            INSERT INTO transcripts VALUES('reused','replacement','2020-01-01T00:00:00Z','synthetic');
            """);

        var result = await store.ApplyHistoryRetentionAsync(preview);

        AssertCommitted(result, deleted: 1, missing: 0, changed: 0);
        Assert.Empty(await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task BinaryCandidateLookupOverridesDeclaredNoCaseIdCollation()
    {
        var (paths, store) = await CreateStoreAsync();
        await RebuildTranscriptsAsync(paths, idDeclaration: "TEXT COLLATE NOCASE");
        await InsertRawAsync(paths, ("one", "original", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        await ExecuteSqlAsync(paths, """
            DELETE FROM transcripts WHERE id='one';
            INSERT INTO transcripts VALUES('ONE','replacement','2020-01-01T00:00:00Z','synthetic');
            """);

        var result = await store.ApplyHistoryRetentionAsync(preview);

        AssertCommitted(result, deleted: 0, missing: 1, changed: 0);
        Assert.Equal(["ONE"], await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task BinaryTimestampLookupOverridesDeclaredNoCaseDateCollation()
    {
        var (paths, store) = await CreateStoreAsync();
        await RebuildTranscriptsAsync(paths, createdDeclaration: "TEXT COLLATE NOCASE");
        await InsertRawAsync(paths, ("one", "original", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        await ExecuteSqlAsync(paths, "UPDATE transcripts SET created_utc='2020-01-01T00:00:00z' WHERE id='one'");

        var result = await store.ApplyHistoryRetentionAsync(preview);

        AssertCommitted(result, deleted: 0, missing: 0, changed: 1);
        Assert.Equal(["one"], await TranscriptIdsAsync(paths));
        Assert.Equal("2020-01-01T00:00:00z", await ScalarAsync<string>(paths,
            "SELECT created_utc FROM transcripts WHERE id='one'"));
    }

    [Fact]
    public async Task EmbeddedNullIdIsNotTruncatedIntoPrefixId()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths,
            ("prefix\0suffix", "nul", "2020-01-01T00:00:00Z"),
            ("prefix", "recent", "2026-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());

        var result = await store.ApplyHistoryRetentionAsync(preview);

        AssertCommitted(result, deleted: 1, missing: 0, changed: 0);
        Assert.Equal(["prefix"], await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task MalformedUtf8TextIdIsPreservedAndCannotAliasValidReplacementCharacterId()
    {
        var (paths, store) = await CreateStoreAsync();
        await ExecuteSqlAsync(paths, """
            INSERT INTO transcripts VALUES(CAST(X'62616480' AS TEXT),'malformed','2020-01-01T00:00:00Z','synthetic');
            INSERT INTO transcripts VALUES('bad�','valid','2020-01-01T00:00:00Z','synthetic');
            """);

        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        var result = await store.ApplyHistoryRetentionAsync(preview);

        Assert.Equal(2, preview.ScannedRows);
        Assert.Equal(1, preview.CandidateCount);
        Assert.Equal(1, preview.PreservedUnusableMetadataRows);
        AssertCommitted(result, deleted: 1, missing: 0, changed: 0);
        Assert.Equal("62616480", await ScalarAsync<string>(paths,
            "SELECT hex(CAST(id AS BLOB)) FROM transcripts"));
    }

    [Fact]
    public async Task ReplacedDatabaseAtSamePathIsRefusedWithoutMutation()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        var originalPath = Path.Combine(_root, "original.db");
        SqliteConnection.ClearAllPools();
        File.Move(paths.Database, originalPath);
        await new NativeStore(paths).InitializeAsync();
        await InsertRawAsync(paths, ("replacement", "content", "2020-01-01T00:00:00Z"));

        var result = await store.ApplyHistoryRetentionAsync(preview);

        AssertRefused(result, HistoryRetentionRefusal.DatabaseChanged);
        Assert.Equal(["replacement"], await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task HardlinkedAliasIsRejectedBeforePreview()
    {
        var (paths, _) = await CreateStoreAsync();
        var aliasPaths = new AppPaths(Path.Combine(_root, "alias"));
        aliasPaths.EnsureCreated();
        Assert.True(CreateHardLink(aliasPaths.Database, paths.Database, IntPtr.Zero),
            $"CreateHardLink failed: {Marshal.GetLastWin32Error()}");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new NativeStore(aliasPaths).PreviewHistoryRetentionAsync(RequestAt2025()));
    }

    [Fact]
    public async Task HeldGuardAllowsNormalSqliteReadButBlocksPathReplacementDuringPreview()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        var replacementAttempted = false;
        store.HistoryRetentionHooks = new()
        {
            AfterPreviewSnapshotCaptured = async _ =>
            {
                Assert.Equal(1L, await ScalarAsync<long>(paths, "SELECT count(*) FROM transcripts"));
                var replacement = Path.Combine(_root, "replacement-attempt.db");
                await File.WriteAllBytesAsync(replacement, [1, 2, 3]);
                replacementAttempted = true;
                var error = Record.Exception(() => File.Move(replacement, paths.Database, true));
                Assert.True(error is IOException or UnauthorizedAccessException,
                    $"Expected a Windows sharing denial, received {error?.GetType().Name ?? "no exception"}.");
            }
        };

        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());

        Assert.True(replacementAttempted);
        Assert.Equal(1, preview.CandidateCount);
    }

    [Theory]
    [InlineData("CASCADE")]
    [InlineData("SET NULL")]
    [InlineData("SET DEFAULT")]
    [InlineData("NO ACTION")]
    public async Task InboundForeignKeyToTranscriptsIsRejectedWithoutMutation(string action)
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        await ExecuteSqlAsync(paths, $"""
            CREATE TABLE sentinel(
                id INTEGER PRIMARY KEY,
                transcript_id TEXT DEFAULT 'old',
                FOREIGN KEY(transcript_id) REFERENCES transcripts(id) ON DELETE {action});
            INSERT INTO sentinel VALUES(1,'old');
            """);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PreviewHistoryRetentionAsync(RequestAt2025()));
        Assert.Equal(1L, await ScalarAsync<long>(paths, "SELECT count(*) FROM transcripts"));
        Assert.Equal(1L, await ScalarAsync<long>(paths, "SELECT count(*) FROM sentinel"));
    }

    [Fact]
    public async Task TranscriptOwnedTriggerIsRejectedAndApplySchemaRecheckPreservesRows()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        await ExecuteSqlAsync(paths, "CREATE TRIGGER transcript_side_effect AFTER DELETE ON transcripts BEGIN DELETE FROM settings; END;");

        var result = await store.ApplyHistoryRetentionAsync(preview);

        AssertRefused(result, HistoryRetentionRefusal.UnsupportedDatabase);
        Assert.Equal(["old"], await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task TranscriptsViewAndVirtualTableAreRejected()
    {
        var (paths, store) = await CreateStoreAsync();
        await ExecuteSqlAsync(paths, "DROP INDEX ix_transcripts_created; DROP TABLE transcripts; CREATE VIEW transcripts AS SELECT 'x' AS id, 'x' AS text, '2020-01-01T00:00:00Z' AS created_utc, 'x' AS provider_id;");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.PreviewHistoryRetentionAsync(RequestAt2025()));

        await ExecuteSqlAsync(paths, "DROP VIEW transcripts; CREATE VIRTUAL TABLE transcripts USING fts5(id, text, created_utc, provider_id);");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.PreviewHistoryRetentionAsync(RequestAt2025()));
    }

    [Fact]
    public async Task UnusualTableNameIsSafelyBoundAndExistingImportMapRelationshipIsAccepted()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        await ExecuteSqlAsync(paths, "CREATE TABLE \"odd'name); SELECT 1; --\"(value TEXT);");

        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        var result = await store.ApplyHistoryRetentionAsync(preview);

        AssertCommitted(result, deleted: 1, missing: 0, changed: 0);
        Assert.Equal(0L, await ScalarAsync<long>(paths, "SELECT count(*) FROM data_import_map"));
    }

    [Fact]
    public async Task CancellationBeforeAdmissionConsumesPreviewAndDoesNotDelete()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ApplyHistoryRetentionAsync(preview, cancellation.Token));

        AssertRefused(await store.ApplyHistoryRetentionAsync(preview), HistoryRetentionRefusal.AlreadyConsumed);
        Assert.Equal(["old"], await TranscriptIdsAsync(paths));
    }

    [Theory]
    [InlineData("during-delete")]
    [InlineData("before-commit")]
    [InlineData("failure-after-delete")]
    public async Task PreCommitCancellationOrFailureRollsBackAllRows(string scenario)
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths,
            ("a", "content", "2020-01-01T00:00:00Z"),
            ("b", "content", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        using var cancellation = new CancellationTokenSource();
        store.HistoryRetentionHooks = scenario switch
        {
            "during-delete" => new()
            {
                AfterDeletion = (count, _) =>
                {
                    if (count == 1) cancellation.Cancel();
                    return Task.CompletedTask;
                }
            },
            "before-commit" => new()
            {
                BeforeCommitDecision = _ =>
                {
                    cancellation.Cancel();
                    return Task.CompletedTask;
                }
            },
            _ => new()
            {
                AfterDeletion = (count, _) => count == 1
                    ? Task.FromException(new IOException("synthetic failure after deletion"))
                    : Task.CompletedTask
            }
        };

        if (scenario == "failure-after-delete")
            await Assert.ThrowsAsync<IOException>(() => store.ApplyHistoryRetentionAsync(preview));
        else
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.ApplyHistoryRetentionAsync(preview, cancellation.Token));

        Assert.Equal(["a", "b"], await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task CancellationAfterCommitDecisionDoesNotInterruptSettlementOrCompletePrematurely()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.HistoryRetentionHooks = new()
        {
            AfterCommitDecision = async _ =>
            {
                cancellation.Cancel();
                entered.SetResult();
                await release.Task;
            }
        };

        var applying = store.ApplyHistoryRetentionAsync(preview, cancellation.Token);
        await entered.Task;
        Assert.False(applying.IsCompleted);
        release.SetResult();

        AssertCommitted(await applying, deleted: 1, missing: 0, changed: 0);
        Assert.Empty(await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task UncertainCommitSettlementReturnsUnknownWithNoCountsAndCannotRetry()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        store.HistoryRetentionHooks = new()
        {
            CommitSettlement = async commit =>
            {
                await commit();
                throw new IOException("synthetic lost commit acknowledgement");
            }
        };

        var result = await store.ApplyHistoryRetentionAsync(preview);

        Assert.Equal(HistoryRetentionApplyStatus.OutcomeUnknown, result.Status);
        Assert.Equal(HistoryRetentionRefusal.None, result.Refusal);
        Assert.Null(result.DeletedRows);
        Assert.Null(result.MissingRows);
        Assert.Null(result.ChangedRows);
        AssertRefused(await store.ApplyHistoryRetentionAsync(preview), HistoryRetentionRefusal.AlreadyConsumed);
        Assert.Empty(await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task PreviewCancellationBeforeAdmissionAndAfterSnapshotIssuesNoPreview()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        using var alreadyCancelled = new CancellationTokenSource();
        alreadyCancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.PreviewHistoryRetentionAsync(RequestAt2025(), alreadyCancelled.Token));

        using var duringPreview = new CancellationTokenSource();
        store.HistoryRetentionHooks = new()
        {
            AfterPreviewSnapshotCaptured = _ =>
            {
                duringPreview.Cancel();
                return Task.CompletedTask;
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.PreviewHistoryRetentionAsync(RequestAt2025(), duringPreview.Token));
        Assert.Equal(["old"], await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task UnsupportedSchemaVersionIsRejectedAtPreviewAndApply()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        await ExecuteSqlAsync(paths, "UPDATE metadata SET value='99' WHERE key='schema_version'");

        AssertRefused(await store.ApplyHistoryRetentionAsync(preview), HistoryRetentionRefusal.UnsupportedDatabase);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PreviewHistoryRetentionAsync(RequestAt2025()));
        Assert.Equal(["old"], await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task Utf16DatabaseIsRejectedAtPreviewWithoutMutation()
    {
        var paths = new AppPaths(_root);
        await CreateNativeSchemaAsync(paths, "UTF-16le");
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new NativeStore(paths).PreviewHistoryRetentionAsync(RequestAt2025()));

        Assert.Equal(1L, await ScalarAsync<long>(paths, "SELECT count(*) FROM transcripts"));
    }

    [Fact]
    public async Task EncodingChangedAfterPreviewIsUnsupportedAndPreservesRows()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        SqliteConnection.ClearAllPools();
        await WriteSqliteEncodingHeaderAsync(paths.Database, 2);

        var result = await store.ApplyHistoryRetentionAsync(preview);

        AssertRefused(result, HistoryRetentionRefusal.UnsupportedDatabase);
        await WriteSqliteEncodingHeaderAsync(paths.Database, 1);
        Assert.Equal(["old"], await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task SchemaEntryLimitPlusOneFailsClosed()
    {
        var (paths, store) = await CreateStoreAsync();
        var sql = new StringBuilder();
        for (var index = 0; index < 129; index++)
            sql.Append($"CREATE TABLE extra_{index}(value TEXT);");
        await ExecuteSqlAsync(paths, sql.ToString());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PreviewHistoryRetentionAsync(RequestAt2025()));
    }

    [Fact]
    public async Task PerEntryForeignKeyLimitPlusOneFailsClosed()
    {
        var (paths, store) = await CreateStoreAsync();
        await ExecuteSqlAsync(paths, BuildForeignKeyTableSql("many_foreign_keys", 257));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PreviewHistoryRetentionAsync(RequestAt2025()));
    }

    [Fact]
    public async Task AggregateForeignKeyLimitPlusOneFailsClosed()
    {
        var (paths, store) = await CreateStoreAsync();
        var sql = new StringBuilder();
        for (var table = 0; table < 5; table++)
            sql.Append(BuildForeignKeyTableSql($"foreign_keys_{table}", 205));
        await ExecuteSqlAsync(paths, sql.ToString());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PreviewHistoryRetentionAsync(RequestAt2025()));
    }

    [Fact]
    public async Task TranscriptColumnLimitPlusOneFailsClosed()
    {
        var (paths, store) = await CreateStoreAsync();
        var extras = string.Join(',', Enumerable.Range(0, 13).Select(index => $"extra_{index} TEXT"));
        await ExecuteSqlAsync(paths, $"DROP INDEX ix_transcripts_created; DROP TABLE transcripts; CREATE TABLE transcripts(id TEXT PRIMARY KEY,text TEXT NOT NULL,created_utc TEXT NOT NULL,provider_id TEXT NOT NULL,{extras});");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PreviewHistoryRetentionAsync(RequestAt2025()));
    }

    [Fact]
    public async Task OversizedDeclaredTypeIsBoundedBeforePreviewMaterializationAndPreservesRows()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        await RebuildTranscriptsAsync(paths, providerDeclaration: $"\"TEXT{new string('X', 4_096)}\"");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PreviewHistoryRetentionAsync(RequestAt2025()));

        Assert.Equal("The transcript column inventory exceeds retention safety bounds.", error.Message);
        Assert.Equal(["old"], await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task OversizedDeclaredTypeIsBoundedDuringApplyAdmissionAndPreservesRows()
    {
        var (paths, store) = await CreateStoreAsync();
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));
        var preview = await store.PreviewHistoryRetentionAsync(RequestAt2025());
        await RebuildTranscriptsAsync(paths, providerDeclaration: $"\"TEXT{new string('X', 4_096)}\"");

        var result = await store.ApplyHistoryRetentionAsync(preview);

        AssertRefused(result, HistoryRetentionRefusal.UnsupportedDatabase);
        Assert.Equal(["old"], await TranscriptIdsAsync(paths));
    }

    [Fact]
    public async Task RetentionLeavesVocabularySnippetsSettingsAndMetadataUnchanged()
    {
        var (paths, store) = await CreateStoreAsync();
        await store.SetSettingAsync("theme", "dark");
        var vocabularyId = await store.AddVocabularyAsync("default", "codex", "Codex");
        var snippetId = await store.AddSnippetAsync("signature", "Regards");
        await InsertRawAsync(paths, ("old", "content", "2020-01-01T00:00:00Z"));

        AssertCommitted(
            await store.ApplyHistoryRetentionAsync(await store.PreviewHistoryRetentionAsync(RequestAt2025())),
            deleted: 1,
            missing: 0,
            changed: 0);

        Assert.Equal("dark", await store.GetSettingAsync("theme"));
        Assert.Equal(vocabularyId, Assert.Single(await store.ListVocabularyAsync()).Id);
        Assert.Equal(snippetId, Assert.Single(await store.ListSnippetsAsync()).Id);
        Assert.Equal("3", await ScalarAsync<string>(paths, "SELECT value FROM metadata WHERE key='schema_version'"));
    }

    [Fact]
    public async Task ImportedTranscriptRetentionPreservesTombstoneAndRepeatImportDoesNotResurrect()
    {
        var paths = new AppPaths(Path.Combine(_root, "native"));
        var legacy = Path.Combine(_root, "legacy", "history.db");
        await CreateTinyLegacyHistoryFixtureAsync(legacy);
        var transfer = new NativeDataTransfer(paths);

        var firstImport = await transfer.ImportLegacyAsync(legacy, DataTransferCategories.History);
        Assert.Equal(1, firstImport.ImportedHistory);
        var store = new NativeStore(paths);
        var importedId = Assert.Single(await TranscriptIdsAsync(paths));
        var preview = await store.PreviewHistoryRetentionAsync(HistoryRetentionRequest.Create(
            HistoryRetentionPolicy.KeepDays(1),
            new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero)));
        AssertCommitted(await store.ApplyHistoryRetentionAsync(preview), deleted: 1, missing: 0, changed: 0);

        Assert.Equal(1L, await ScalarAsync<long>(paths, "SELECT count(*) FROM data_import_sources"));
        Assert.Equal(1L, await ScalarAsync<long>(paths, "SELECT count(*) FROM data_import_map"));
        Assert.Equal(importedId, await ScalarAsync<string>(paths, "SELECT native_id FROM data_import_map"));
        var secondImport = await transfer.ImportLegacyAsync(legacy, DataTransferCategories.History);
        Assert.Equal(0, secondImport.ImportedHistory);
        Assert.Equal(1, secondImport.AlreadyImportedHistory);
        Assert.Empty(await TranscriptIdsAsync(paths));
        Assert.Equal(1L, await ScalarAsync<long>(paths, "SELECT count(*) FROM data_import_map"));
    }

    private async Task<(AppPaths Paths, NativeStore Store)> CreateStoreAsync(HistoryRetentionLimits? limits = null)
    {
        var paths = new AppPaths(_root);
        var store = new NativeStore(paths);
        if (limits is not null) store.HistoryRetentionLimits = limits;
        await store.InitializeAsync();
        return (paths, store);
    }

    private static HistoryRetentionRequest RequestAt2025() => HistoryRetentionRequest.Create(
        HistoryRetentionPolicy.KeepDays(1),
        new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero));

    private static async Task InsertRawAsync(AppPaths paths, params (object? Id, object Text, object? CreatedUtc)[] rows)
    {
        await using var connection = new SqliteConnection($"Data Source={paths.Database};Pooling=False");
        await connection.OpenAsync();
        foreach (var row in rows)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO transcripts(id,text,created_utc,provider_id) VALUES($id,$text,$created,'synthetic')";
            command.Parameters.AddWithValue("$id", row.Id ?? DBNull.Value);
            command.Parameters.AddWithValue("$text", row.Text);
            command.Parameters.AddWithValue("$created", row.CreatedUtc ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task EnableWalAsync(AppPaths paths)
    {
        await using var connection = new SqliteConnection($"Data Source={paths.Database};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL";
        await command.ExecuteScalarAsync();
    }

    private static async Task<T> ScalarAsync<T>(AppPaths paths, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={paths.Database};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteSqlAsync(AppPaths paths, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={paths.Database};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string[]> TranscriptIdsAsync(AppPaths paths)
    {
        await using var connection = new SqliteConnection($"Data Source={paths.Database};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM transcripts ORDER BY id";
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.Add(reader.GetString(0));
        return ids.ToArray();
    }

    private static string BuildForeignKeyTableSql(string tableName, int count)
    {
        var columns = string.Join(',', Enumerable.Range(0, count).Select(index =>
            $"column_{index} TEXT REFERENCES data_import_sources(source_id)"));
        return $"CREATE TABLE {tableName}(id INTEGER PRIMARY KEY,{columns});";
    }

    private static async Task CreateTinyLegacyHistoryFixtureAsync(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE schema_info(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            INSERT INTO schema_info VALUES('version','5');
            CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL,updated_at TEXT NOT NULL);
            CREATE TABLE records(id TEXT PRIMARY KEY,type TEXT NOT NULL,content TEXT,content_preview TEXT,file_path TEXT,created_at TEXT NOT NULL);
            CREATE TABLE vocabulary(id INTEGER PRIMARY KEY,profile TEXT,spoken TEXT,replacement TEXT);
            CREATE TABLE snippets(id TEXT PRIMARY KEY,name TEXT,content TEXT);
            INSERT INTO records(id,type,content,content_preview,file_path,created_at)
            VALUES('legacy-one','transcript','synthetic legacy transcript',NULL,NULL,'2020-01-01T00:00:00Z');
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task CreateNativeSchemaAsync(AppPaths paths, string encoding)
    {
        paths.EnsureCreated();
        await using var connection = new SqliteConnection($"Data Source={paths.Database};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            PRAGMA encoding='{encoding}';
            CREATE TABLE metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            INSERT INTO metadata VALUES('schema_version','2');
            CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            CREATE TABLE transcripts(id TEXT PRIMARY KEY,text TEXT NOT NULL,created_utc TEXT NOT NULL,provider_id TEXT NOT NULL);
            CREATE INDEX ix_transcripts_created ON transcripts(created_utc DESC);
            CREATE TABLE vocabulary(id INTEGER PRIMARY KEY AUTOINCREMENT,profile TEXT NOT NULL,spoken TEXT NOT NULL,replacement TEXT NOT NULL);
            CREATE TABLE snippets(id INTEGER PRIMARY KEY AUTOINCREMENT,name TEXT NOT NULL,content TEXT NOT NULL);
            CREATE TABLE data_import_sources(source_id TEXT PRIMARY KEY,first_import_utc TEXT NOT NULL,last_import_utc TEXT NOT NULL);
            CREATE TABLE data_import_map(
                source_id TEXT NOT NULL,source_table TEXT NOT NULL,legacy_id TEXT NOT NULL,native_id TEXT NOT NULL,imported_utc TEXT NOT NULL,
                PRIMARY KEY(source_id,source_table,legacy_id),
                FOREIGN KEY(source_id) REFERENCES data_import_sources(source_id) ON DELETE CASCADE);
            CREATE INDEX ix_data_import_map_native ON data_import_map(source_table,native_id);
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WriteSqliteEncodingHeaderAsync(string path, byte encoding)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Position = 56;
        await stream.WriteAsync(new byte[] { 0, 0, 0, encoding });
        await stream.FlushAsync();
    }

    private static Task RebuildTranscriptsAsync(
        AppPaths paths,
        string idDeclaration = "TEXT",
        string createdDeclaration = "TEXT",
        string providerDeclaration = "TEXT") => ExecuteSqlAsync(paths, $"""
            DROP INDEX ix_transcripts_created;
            ALTER TABLE transcripts RENAME TO previous_transcripts;
            CREATE TABLE transcripts(
                id {idDeclaration} PRIMARY KEY,
                text TEXT NOT NULL,
                created_utc {createdDeclaration} NOT NULL,
                provider_id {providerDeclaration} NOT NULL);
            INSERT INTO transcripts(id,text,created_utc,provider_id)
                SELECT id,text,created_utc,provider_id FROM previous_transcripts;
            DROP TABLE previous_transcripts;
            CREATE INDEX ix_transcripts_created ON transcripts(created_utc DESC);
            """);

    private static void AssertCommitted(HistoryRetentionApplyResult result, int deleted, int missing, int changed)
    {
        Assert.Equal(HistoryRetentionApplyStatus.Committed, result.Status);
        Assert.Equal(HistoryRetentionRefusal.None, result.Refusal);
        Assert.Equal(deleted, result.DeletedRows);
        Assert.Equal(missing, result.MissingRows);
        Assert.Equal(changed, result.ChangedRows);
    }

    private static void AssertRefused(HistoryRetentionApplyResult result, HistoryRetentionRefusal refusal)
    {
        Assert.Equal(HistoryRetentionApplyStatus.Refused, result.Status);
        Assert.Equal(refusal, result.Refusal);
        Assert.Null(result.DeletedRows);
        Assert.Null(result.MissingRows);
        Assert.Null(result.ChangedRows);
    }

    private static void AssertLimitExceeded(HistoryRetentionPreview preview, int expectedScannedRows)
    {
        Assert.Equal(HistoryRetentionPreviewStatus.LimitExceeded, preview.Status);
        Assert.Equal(expectedScannedRows, preview.ScannedRows);
        Assert.Null(preview.CandidateCount);
        Assert.False(preview.CountsComplete);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);
}
