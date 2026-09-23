using Microsoft.Data.Sqlite;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

[Collection("RecoverySerial")]
public sealed class RecoverySessionTests
{
    [Fact]
    public async Task PostReadinessObservationTimesOutBeforeRegressionRescueReleasesDelayedSettlement()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateLiveOwnerAsync();
        await using var owner = session;
        await using var blocked = new RecoveryBlockedOperation<RecoveryResult>(
            releaseOnly: true,
            settlementTimeout: TimeSpan.FromMilliseconds(25));
        var regressionRescue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            fixture.Store.RecoveryHooks = new()
            {
                BeforePendingInsertAsync = async ct =>
                {
                    await blocked.CancellableHook(ct);
                    await regressionRescue.Task;
                }
            };
            blocked.Start(owner.RegisterCompleteAsync);
            await blocked.WaitUntilEnteredAsync(TimeSpan.FromSeconds(5));
            blocked.StartDisposal(() => owner.DisposeAsync().AsTask());
            Assert.False(blocked.IsDisposalCompleted);
            blocked.CancelAndRelease();

            var observation = blocked.ObserveOperationAsync();
            var completed = await Task.WhenAny(observation, Task.Delay(TimeSpan.FromMilliseconds(250)));
            Assert.Same(observation, completed);
            var error = await Assert.ThrowsAsync<RecoverySettlementTimeoutException>(() => observation);
            Assert.False(error.OwnershipSettled);
        }
        finally
        {
            // On success, rescue follows the inner-outcome assertion; on failure, it precedes disposal.
            regressionRescue.TrySetResult();
        }

        Assert.Equal(RecoveryResultCode.Cancelled, (await blocked.ObserveOperationAsync()).Code);
        await blocked.ObserveDisposalAsync();
        Assert.True(File.Exists(capture.Artifact.Path));
    }

    [Fact]
    public async Task ReadinessFailureSettlesLateBlockedOperationWithinInnerCleanup()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateLiveOwnerAsync();
        await using var owner = session;
        await using var blocked = new RecoveryBlockedOperation<RecoveryResult>(
            delayHookAdmission: true,
            settlementTimeout: TimeSpan.FromMilliseconds(100));
        fixture.Store.RecoveryHooks = new() { BeforePendingInsertAsync = blocked.CancellableHook };
        blocked.Start(owner.RegisterCompleteAsync);

        try
        {
            var error = await Assert.ThrowsAsync<RecoveryReadinessTimeoutException>(
                () => blocked.WaitUntilEnteredAsync(TimeSpan.FromMilliseconds(25)));
            Assert.True(error.OwnershipSettled);
        }
        finally
        {
            // This outer escape hatch retires the deliberately late hook if the inner cleanup regresses.
            blocked.ReleaseLateAdmissionForRegression();
        }

        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Empty((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task DisposeWaitsForBlockedRegistrationAndCancellationReleasesTheClaim()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateLiveOwnerAsync();
        await using var owner = session;
        await using var blocked = new RecoveryBlockedOperation<RecoveryResult>();
        fixture.Store.RecoveryHooks = new() { BeforePendingInsertAsync = blocked.CancellableHook };
        blocked.Start(owner.RegisterCompleteAsync);
        await blocked.WaitUntilEnteredAsync(TimeSpan.FromSeconds(5));
        blocked.StartDisposal(() => owner.DisposeAsync().AsTask());
        Assert.False(blocked.IsDisposalCompleted);
        blocked.CancelAndRelease();
        Assert.Equal(RecoveryResultCode.Cancelled, (await blocked.ObserveOperationAsync()).Code);
        await blocked.ObserveDisposalAsync();
        Assert.True(File.Exists(capture.Artifact.Path));

        fixture.Store.RecoveryHooks = new();
        var replacement = fixture.Service.CreateLiveOwner(capture.SessionId,
            new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero), RecoveryTestFixture.Request(), capture);
        await using var replacementOwner = replacement;
        Assert.Equal(RecoveryResultCode.Success, (await replacementOwner.RegisterCompleteAsync()).Code);
    }

    [Fact]
    public async Task DisposeWaitsForBlockedReadAndCancellationPreservesReopenAuthority()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await using var owner = session;
        var selection = owner.Descriptor!.Selection;
        await using var blocked = new RecoveryBlockedOperation<RecoveryReadResult>();
        fixture.Store.RecoveryHooks = new() { BeforeOpenReadAsync = blocked.CancellableHook };
        blocked.Start(owner.OpenReadAsync);
        await blocked.WaitUntilEnteredAsync(TimeSpan.FromSeconds(5));
        blocked.StartDisposal(() => owner.DisposeAsync().AsTask());
        Assert.False(blocked.IsDisposalCompleted);
        blocked.CancelAndRelease();
        Assert.Equal(RecoveryResultCode.Cancelled, (await blocked.ObserveOperationAsync()).Code);
        await blocked.ObserveDisposalAsync();
        fixture.Store.RecoveryHooks = new();
        var reopened = await fixture.Service.OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Success, reopened.Code);
        await using var reopenedOwner = reopened.Session!;
        Assert.True(File.Exists(capture.Artifact.Path));
    }

    [Fact]
    public async Task DisposeWaitsForBlockedSaveAndCancellationRollsBackBeforeCommitDecision()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await using var owner = session;
        Assert.Equal(RecoveryResultCode.Success, (await owner.OpenReadAsync()).Code);
        await using var blocked = new RecoveryBlockedOperation<RecoveryResult>();
        fixture.Store.RecoveryHooks = new() { BeforeHistoryCommitAsync = blocked.CancellableHook };
        blocked.Start(ct => owner.CommitTranscriptAsync("cancelled before decision", ct));
        await blocked.WaitUntilEnteredAsync(TimeSpan.FromSeconds(5));
        blocked.StartDisposal(() => owner.DisposeAsync().AsTask());
        Assert.False(blocked.IsDisposalCompleted);
        blocked.CancelAndRelease();
        Assert.Equal(RecoveryResultCode.Cancelled, (await blocked.ObserveOperationAsync()).Code);
        await blocked.ObserveDisposalAsync();
        fixture.Store.RecoveryHooks = new();
        Assert.Empty(await fixture.Store.ListTranscriptsAsync());
        Assert.Equal(RecoveryState.Pending, Assert.Single((await fixture.Service.ListAsync()).Items).State);
        Assert.True(File.Exists(capture.Artifact.Path));
    }

    [Fact]
    public async Task CancellationAfterHistoryCommitDecisionStillPublishesCommittedSuccess()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, _) = await fixture.CreateRegisteredAsync();
        await using var owner = session;
        Assert.Equal(RecoveryResultCode.Success, (await owner.OpenReadAsync()).Code);
        await using var blocked = new RecoveryBlockedOperation<RecoveryResult>(releaseOnly: true);
        fixture.Store.RecoveryHooks = new() { AfterHistoryCommitAsync = blocked.ReleaseOnlyHook };
        blocked.Start(ct => owner.CommitTranscriptAsync("committed decision", ct));
        await blocked.WaitUntilEnteredAsync(TimeSpan.FromSeconds(5));
        blocked.StartDisposal(() => owner.DisposeAsync().AsTask());
        Assert.False(blocked.IsDisposalCompleted);
        blocked.CancelAndRelease();
        var result = await blocked.ObserveOperationAsync();
        await blocked.ObserveDisposalAsync();
        Assert.Equal(RecoveryResultCode.Success, result.Code);
        Assert.True(result.HistoryCommitted);
        Assert.Single(await fixture.Store.ListTranscriptsAsync());
    }

    [Fact]
    public async Task DisposeWaitsForBlockedCleanupAndCancellationPreservesAuthorizedItem()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await using var owner = session;
        using (var blocker = new FileStream(capture.Artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(RecoveryResultCode.CleanupPending, (await owner.DiscardAsync()).Code);
        await using var blocked = new RecoveryBlockedOperation<RecoveryResult>();
        fixture.Store.RecoveryHooks = new() { BeforeCleanupArtifactAsync = blocked.CancellableHook };
        blocked.Start(owner.CompleteCleanupAsync);
        await blocked.WaitUntilEnteredAsync(TimeSpan.FromSeconds(5));
        blocked.StartDisposal(() => owner.DisposeAsync().AsTask());
        Assert.False(blocked.IsDisposalCompleted);
        blocked.CancelAndRelease();
        Assert.Equal(RecoveryResultCode.Cancelled, (await blocked.ObserveOperationAsync()).Code);
        await blocked.ObserveDisposalAsync();
        fixture.Store.RecoveryHooks = new();
        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Equal(RecoveryState.DiscardRequested, Assert.Single((await fixture.Service.ListAsync()).Items).State);
    }

    [Fact]
    public async Task FailedReconciliationThenDiscardRetriesWithoutLosingTrustedAuthority()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateLiveOwnerAsync();
        await using var owner = session;
        fixture.Store.RecoveryHooks = new() { AfterPendingCommit = () => throw new IOException("lost registration acknowledgement") };
        Assert.Equal(RecoveryResultCode.PersistenceUncertain, (await owner.RegisterCompleteAsync()).Code);
        fixture.Store.RecoveryHooks = new() { BeforeReconcileAsync = _ => Task.FromException(new IOException("reconcile unavailable")) };

        Assert.Equal(RecoveryResultCode.PersistenceUncertain, (await owner.DiscardAsync()).Code);
        Assert.True(File.Exists(capture.Artifact.Path));
        fixture.Store.RecoveryHooks = new();
        Assert.Equal(RecoveryResultCode.Success, (await owner.DiscardAsync()).Code);
        Assert.False(File.Exists(capture.Artifact.Path));
    }

    [Fact]
    public async Task UncertainRegistrationRejectsImmutableDriftEvenWhenSelectionIsUnchanged()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateLiveOwnerAsync();
        await using var owner = session;
        fixture.Store.RecoveryHooks = new() { AfterPendingCommit = () => throw new IOException("lost registration acknowledgement") };
        Assert.Equal(RecoveryResultCode.PersistenceUncertain, (await owner.RegisterCompleteAsync()).Code);
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "UPDATE pending_recordings SET provider_id='conflicting-provider' WHERE recording_id=$id";
            command.Parameters.AddWithValue("$id", capture.SessionId.ToString("D"));
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        fixture.Store.RecoveryHooks = new();

        Assert.Equal(RecoveryResultCode.Conflict, (await owner.RegisterCompleteAsync()).Code);
        Assert.Equal(RecoveryResultCode.Conflict, (await owner.DiscardAsync()).Code);
        Assert.True(File.Exists(capture.Artifact.Path));
    }

    [Fact]
    public async Task ReopenedUncertainSaveReconcilesToCleanupOnlyBeforeDiscard()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        var selection = session.Descriptor!.Selection;
        await session.DisposeAsync();
        var opened = await fixture.Service.OpenSelectedAsync(selection);
        await using var owner = opened.Session!;
        Assert.Equal(RecoveryResultCode.Success, (await owner.OpenReadAsync()).Code);
        fixture.Store.RecoveryHooks = new() { AfterHistoryCommit = () => throw new IOException("lost history acknowledgement") };
        Assert.Equal(RecoveryResultCode.PersistenceUncertain, (await owner.CommitTranscriptAsync("durable final")).Code);
        fixture.Store.RecoveryHooks = new();

        var discarded = await owner.DiscardAsync();

        Assert.Equal(RecoveryResultCode.Success, discarded.Code);
        Assert.Single(await fixture.Store.ListTranscriptsAsync());
        Assert.False(File.Exists(capture.Artifact.Path));
        Assert.Empty((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task RemovalCommitAcknowledgementLossReconcilesToTerminalSuccess()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await using var owner = session;
        fixture.Store.RecoveryHooks = new() { AfterRemovalCommit = () => throw new IOException("lost removal acknowledgement") };

        Assert.Equal(RecoveryResultCode.CleanupPending, (await owner.DiscardAsync()).Code);
        Assert.False(File.Exists(capture.Artifact.Path));
        fixture.Store.RecoveryHooks = new();
        var reconciled = await owner.CompleteCleanupAsync();

        Assert.Equal(RecoveryResultCode.Success, reconciled.Code);
        Assert.True(reconciled.CleanupCompleted);
        Assert.Equal(reconciled, await owner.DiscardAsync());
        Assert.Empty((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task ConflictNeverReplacesTrustedDescriptorOrAuthorizesARepeatedDiscard()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await using var owner = session;
        var trusted = owner.Descriptor!;
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "UPDATE pending_recordings SET provider_id='conflicting-provider' WHERE recording_id=$id";
            command.Parameters.AddWithValue("$id", trusted.RecordingId.ToString("D"));
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        Assert.Equal(RecoveryResultCode.Conflict, (await owner.DiscardAsync()).Code);
        Assert.Equal("local-provider", owner.Descriptor!.Provider.ProviderId);
        Assert.Equal(RecoveryResultCode.Conflict, (await owner.DiscardAsync()).Code);
        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Single((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task CleanupAdmissionRejectsCurrentDescriptorDriftBeforeDeletingAudio()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await using var owner = session;
        using (var blocker = new FileStream(capture.Artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(RecoveryResultCode.CleanupPending, (await owner.DiscardAsync()).Code);
        var trusted = owner.Descriptor!;
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "UPDATE pending_recordings SET provider_id='conflicting-provider' WHERE recording_id=$id";
            command.Parameters.AddWithValue("$id", trusted.RecordingId.ToString("D"));
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        Assert.Equal(RecoveryResultCode.Conflict, (await owner.CompleteCleanupAsync()).Code);
        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Equal("local-provider", owner.Descriptor!.Provider.ProviderId);
    }

    [Theory]
    [InlineData("DELETE FROM pending_recordings", RecoveryResultCode.Conflict)]
    [InlineData("CREATE TRIGGER pending_cleanup_forbidden AFTER UPDATE ON pending_recordings BEGIN SELECT 1; END", RecoveryResultCode.PersistenceUncertain)]
    public async Task CleanupAdmissionPreservesAudioWhenCurrentRowOrSchemaIsUnavailable(string mutation, RecoveryResultCode expected)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await using var owner = session;
        using (var blocker = new FileStream(capture.Artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(RecoveryResultCode.CleanupPending, (await owner.DiscardAsync()).Code);
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = mutation;
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(expected, (await owner.CompleteCleanupAsync()).Code);
        Assert.True(File.Exists(capture.Artifact.Path));
    }

    [Fact]
    public async Task InvalidLiveMetadataStillReturnsOwnerAndPreservesAudioWithFixedRegistrationFailure()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var request = RecoveryTestFixture.Request(profile: new string('p', 257), vocabulary: []);

        var (session, capture) = await fixture.CreateLiveOwnerAsync(request: request);
        await using var owner = session;

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, (await owner.RegisterCompleteAsync()).Code);
        Assert.Equal(RecoveryResultCode.UnavailableMetadata, (await owner.DiscardAsync()).Code);
        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Empty((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task ThrowingProviderMetadataStillReturnsOwnerAndFixedRegistrationFailure()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var request = RecoveryTestFixture.Request(provider: new ThrowingCapabilitiesProvider());

        var (session, capture) = await fixture.CreateLiveOwnerAsync(request: request);
        await using var owner = session;

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, (await owner.RegisterCompleteAsync()).Code);
        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Empty((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task OversizedVocabularyStillReturnsOwnerBeforeBoundedRegistrationRefusal()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var phrase = new string('\u0001', 4096);
        var vocabulary = Enumerable.Range(0, RecoveryVocabularyCodec.MaxEntries)
            .Select(index => new VocabularyEntry(index, "p", phrase, phrase)).ToArray();
        var request = RecoveryTestFixture.Request(profile: "p", vocabulary: vocabulary);

        var (session, capture) = await fixture.CreateLiveOwnerAsync(request: request);
        await using var owner = session;

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, (await owner.RegisterCompleteAsync()).Code);
        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Empty((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task SuccessfulCleanupIsTerminalAcrossAllRepeatedOwnerActions()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await using var owner = session;

        var settled = await owner.DiscardAsync();
        Assert.Equal(RecoveryResultCode.Success, settled.Code);
        Assert.Equal(settled, await owner.RegisterCompleteAsync());
        Assert.Equal(settled, await owner.DiscardAsync());
        Assert.Equal(settled, await owner.CompleteCleanupAsync());
        Assert.False(File.Exists(capture.Artifact.Path));
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        Assert.Empty(await fixture.Store.ListTranscriptsAsync());
    }

    [Theory]
    [InlineData("id")]
    [InlineData("text")]
    [InlineData("created_utc")]
    [InlineData("provider_id")]
    public async Task RecoveryHistoryEqualityIsExactEvenWhenAColumnDeclaresNoCase(string collatedColumn)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        await using var owner = session;
        var descriptor = owner.Descriptor!;
        var exactId = descriptor.RecordingId.ToString("D");
        var exactCreated = descriptor.CreatedUtc.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var columns = new[] { "id", "text", "created_utc", "provider_id" };
        static string Definition(string column, string collated) => column switch
        {
            "id" => $"id TEXT{(column == collated ? " COLLATE NOCASE" : "")} PRIMARY KEY",
            _ => $"{column} TEXT{(column == collated ? " COLLATE NOCASE" : "")} NOT NULL"
        };
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = $"DROP TABLE transcripts; CREATE TABLE transcripts({string.Join(',', columns.Select(column => Definition(column, collatedColumn)))}); CREATE INDEX ix_transcripts_created ON transcripts(created_utc DESC); INSERT INTO transcripts VALUES($id,$text,$created,$provider);";
            command.Parameters.AddWithValue("$id", collatedColumn == "id" ? exactId.ToUpperInvariant() : exactId);
            command.Parameters.AddWithValue("$text", collatedColumn == "text" ? "Exact FINAL" : "exact final");
            command.Parameters.AddWithValue("$created", collatedColumn == "created_utc" ? exactCreated.ToLowerInvariant() : exactCreated);
            command.Parameters.AddWithValue("$provider", collatedColumn == "provider_id" ? descriptor.Provider.ProviderId.ToUpperInvariant() : descriptor.Provider.ProviderId);
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(RecoveryResultCode.Success, (await owner.OpenReadAsync()).Code);
        var result = await owner.CommitTranscriptAsync("exact final");

        Assert.Equal(RecoveryResultCode.Conflict, result.Code);
        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Equal(RecoveryState.Pending, Assert.Single((await fixture.Service.ListAsync()).Items).State);
    }

    [Fact]
    public async Task CancellationBeforeSerializedEntryReturnsFixedCancelledResult()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, _) = await fixture.CreateLiveOwnerAsync();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var result = await session.RegisterCompleteAsync(cancelled.Token);

        Assert.Equal(RecoveryResultCode.Cancelled, result.Code);
        Assert.Equal(RecoveryRegistrationKnowledge.NotAttempted, session.RegistrationKnowledge);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task ReadProtectionAllowsProviderReadAndAtomicSaveThenCheckedCleanupRemovesOnlyOwnedData()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        var descriptor = session.Descriptor!;

        var read = await session.OpenReadAsync();
        Assert.Equal(RecoveryResultCode.Success, read.Code);
        using (var providerRead = new FileStream(capture.Artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(descriptor.WavBytes, providerRead.Length);

        var saved = await session.CommitTranscriptAsync("exact interpreted final");
        Assert.Equal(RecoveryResultCode.Success, saved.Code);
        Assert.True(saved.HistoryCommitted);
        Assert.Equal(RecoveryState.SavedCleanupPending, saved.State);
        Assert.True(File.Exists(capture.Artifact.Path));
        var transcript = Assert.Single(await fixture.Store.ListTranscriptsAsync());
        Assert.Equal(descriptor.RecordingId.ToString("D"), transcript.Id);
        Assert.Equal("exact interpreted final", transcript.Text);
        Assert.Equal(descriptor.CreatedUtc, transcript.CreatedUtc);
        Assert.Equal("local-provider", transcript.ProviderId);

        var cleanup = await session.CompleteCleanupAsync();
        Assert.Equal(RecoveryResultCode.Success, cleanup.Code);
        Assert.True(cleanup.CleanupCompleted);
        Assert.False(File.Exists(capture.Artifact.Path));
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task CommitWithoutSessionOwnedReadProtectionCannotWriteHistory()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, _) = await fixture.CreateRegisteredAsync();

        var result = await session.CommitTranscriptAsync("must not commit");

        Assert.Equal(RecoveryResultCode.UnavailableArtifact, result.Code);
        Assert.Empty(await fixture.Store.ListTranscriptsAsync());
        Assert.Equal(RecoveryState.Pending, Assert.Single((await fixture.Service.ListAsync()).Items).State);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task HistoryInsertAndStateUpdateRollbackTogetherWhenTransactionFails()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, _) = await fixture.CreateRegisteredAsync();
        Assert.Equal(RecoveryResultCode.Success, (await session.OpenReadAsync()).Code);
        fixture.Store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            AfterHistoryInsertBeforeStateUpdate = () => throw new IOException("injected transaction interruption")
        };

        var result = await session.CommitTranscriptAsync("rolled back");

        Assert.Equal(RecoveryResultCode.PersistenceUncertain, result.Code);
        Assert.Empty(await fixture.Store.ListTranscriptsAsync());
        Assert.Equal(RecoveryState.Pending, Assert.Single((await fixture.Service.ListAsync()).Items).State);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task PendingInsertRollbackLeavesNoRowAndExactAudioCanBeRegisteredOnRetry()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateLiveOwnerAsync();
        var original = await File.ReadAllBytesAsync(capture.Artifact.Path);
        fixture.Store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            AfterPendingInsertBeforeCommit = () => throw new IOException("injected pending transaction interruption")
        };

        var uncertain = await session.RegisterCompleteAsync();

        Assert.Equal(RecoveryResultCode.PersistenceUncertain, uncertain.Code);
        Assert.Equal(RecoveryRegistrationKnowledge.OutcomeUnknown, session.RegistrationKnowledge);
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        Assert.Equal(original, await File.ReadAllBytesAsync(capture.Artifact.Path));
        fixture.Store.RecoveryHooks = new();
        var retried = await session.RegisterCompleteAsync();
        Assert.Equal(RecoveryResultCode.Success, retried.Code);
        Assert.Single((await fixture.Service.ListAsync()).Items);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task ConflictingHistoryIdentityIsNeverOverwrittenAndPendingStateRemains()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, _) = await fixture.CreateRegisteredAsync();
        var descriptor = session.Descriptor!;
        await fixture.Store.AddTranscriptAsync(new(
            descriptor.RecordingId.ToString("D"), "conflicting text", descriptor.CreatedUtc, descriptor.Provider.ProviderId));
        Assert.Equal(RecoveryResultCode.Success, (await session.OpenReadAsync()).Code);

        var result = await session.CommitTranscriptAsync("intended final");

        Assert.Equal(RecoveryResultCode.Conflict, result.Code);
        var transcript = Assert.Single(await fixture.Store.ListTranscriptsAsync());
        Assert.Equal("conflicting text", transcript.Text);
        Assert.Equal(RecoveryState.Pending, Assert.Single((await fixture.Service.ListAsync()).Items).State);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task IdenticalExistingHistoryIsRecognizedAndPendingAdvancesWithoutDuplicate()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, _) = await fixture.CreateRegisteredAsync();
        var descriptor = session.Descriptor!;
        await fixture.Store.AddTranscriptAsync(new(
            descriptor.RecordingId.ToString("D"), "same final", descriptor.CreatedUtc, descriptor.Provider.ProviderId));
        Assert.Equal(RecoveryResultCode.Success, (await session.OpenReadAsync()).Code);

        var result = await session.CommitTranscriptAsync("same final");

        Assert.Equal(RecoveryResultCode.Success, result.Code);
        Assert.True(result.HistoryCommitted);
        Assert.Equal(RecoveryState.SavedCleanupPending, result.State);
        Assert.Single(await fixture.Store.ListTranscriptsAsync());
        await session.DisposeAsync();
    }

    [Fact]
    public async Task SavedCleanupRemainsCleanupOnlyAfterHistoryRetentionDeletesTranscript()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        Assert.Equal(RecoveryResultCode.Success, (await session.OpenReadAsync()).Code);
        Assert.Equal(RecoveryResultCode.Success, (await session.CommitTranscriptAsync("retained final")).Code);
        var selection = session.Descriptor!.Selection;
        await session.DisposeAsync();
        var request = HistoryRetentionRequest.Create(
            HistoryRetentionPolicy.KeepDays(1),
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var preview = await fixture.Store.PreviewHistoryRetentionAsync(request);
        Assert.Equal(HistoryRetentionApplyStatus.Committed, (await fixture.Store.ApplyHistoryRetentionAsync(preview)).Status);
        Assert.Empty(await fixture.Store.ListTranscriptsAsync());

        var reopened = await fixture.Service.OpenSelectedAsync(selection);

        Assert.Equal(RecoveryResultCode.Success, reopened.Code);
        Assert.Equal(RecoveryState.SavedCleanupPending, reopened.Session!.Descriptor!.State);
        Assert.Equal(RecoveryResultCode.Success, (await reopened.Session.CompleteCleanupAsync()).Code);
        Assert.False(File.Exists(capture.Artifact.Path));
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        await reopened.Session.DisposeAsync();
    }

    [Fact]
    public async Task DiscardStateSurvivesSharingFailureAndLaterCleanupSucceedsWithoutProviderAccess()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        using var blocker = new FileStream(capture.Artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read);

        var first = await session.DiscardAsync();

        Assert.Equal(RecoveryResultCode.CleanupPending, first.Code);
        Assert.Equal(RecoveryState.DiscardRequested, first.State);
        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Equal(RecoveryState.DiscardRequested, Assert.Single((await fixture.Service.ListAsync()).Items).State);
        blocker.Dispose();
        var completed = await session.CompleteCleanupAsync();
        Assert.Equal(RecoveryResultCode.Success, completed.Code);
        Assert.False(File.Exists(capture.Artifact.Path));
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task RetainedOwnerMakesSecondOpenBusyUntilDisposeThenSameSelectionIsAdmitted()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        var selection = owner.Descriptor!.Selection;

        var busy = await fixture.Service.OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Busy, busy.Code);
        Assert.Null(busy.Session);
        Assert.True(File.Exists(capture.Artifact.Path));

        await owner.DisposeAsync();
        var admitted = await fixture.Service.OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Success, admitted.Code);
        Assert.NotNull(admitted.Session);
        await admitted.Session.DisposeAsync();
    }

    [Fact]
    public async Task UncertainCommittedRegistrationReconcilesWithoutChangingItsDescriptor()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateLiveOwnerAsync();
        fixture.Store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            AfterPendingCommit = () => throw new IOException("injected post-commit publication loss")
        };

        var uncertain = await session.RegisterCompleteAsync();
        Assert.Equal(RecoveryResultCode.PersistenceUncertain, uncertain.Code);
        Assert.Equal(RecoveryRegistrationKnowledge.OutcomeUnknown, session.RegistrationKnowledge);
        Assert.Single((await fixture.Service.ListAsync()).Items);
        fixture.Store.RecoveryHooks = new();

        var reconciled = await session.RegisterCompleteAsync();
        Assert.Equal(RecoveryResultCode.Success, reconciled.Code);
        Assert.Equal(RecoveryRegistrationKnowledge.Present, session.RegistrationKnowledge);
        Assert.Equal(capture.AcceptedSamples, session.Descriptor!.AcceptedSamples);
        Assert.Single((await fixture.Service.ListAsync()).Items);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task UncertainAtomicHistoryCommitReconcilesExactCommitWithoutDuplicateHistory()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, _) = await fixture.CreateRegisteredAsync();
        Assert.Equal(RecoveryResultCode.Success, (await session.OpenReadAsync()).Code);
        fixture.Store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            AfterHistoryCommit = () => throw new IOException("injected post-commit publication loss")
        };

        var uncertain = await session.CommitTranscriptAsync("stable final");
        Assert.Equal(RecoveryResultCode.PersistenceUncertain, uncertain.Code);
        Assert.Single(await fixture.Store.ListTranscriptsAsync());
        fixture.Store.RecoveryHooks = new();
        Assert.Equal(RecoveryResultCode.Success, (await session.OpenReadAsync()).Code);

        var reconciled = await session.CommitTranscriptAsync("stable final");
        Assert.Equal(RecoveryResultCode.Success, reconciled.Code);
        Assert.True(reconciled.HistoryCommitted);
        Assert.Equal(RecoveryState.SavedCleanupPending, reconciled.State);
        Assert.Single(await fixture.Store.ListTranscriptsAsync());
        await session.DisposeAsync();
    }

    private sealed class ThrowingCapabilitiesProvider : ITranscriptionProvider
    {
        public ProviderCapabilities Capabilities => throw new InvalidOperationException("capabilities unavailable");
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("must not transcribe");
    }
}
