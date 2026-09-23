using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

[Collection("RecoverySerial")]
public sealed class RecorderRecoveryTests
{
    [Fact]
    public async Task ExternalRecoveryCancellationRetainsPendingAudioUntilDeliberateRetry()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        var provider = new RecoveryProvider
        {
            Text = "recovered after deliberate retry",
            Block = true,
            IgnoreCancellation = true
        };
        using var retryCancellation = new CancellationTokenSource();
        await using var recorder = fixture.CreateCoordinator();

        var action = recorder.RecoverAsync(
            selection,
            (_, _) => Task.FromResult(new ResolvedRecoveryProvider(fixture.Configuration, provider)),
            retryCancellation.Token);
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        retryCancellation.Cancel();
        Assert.False(action.IsCompleted);
        Assert.True(recorder.Snapshot.Busy);
        Assert.True(File.Exists(fixture.LastCapturePath));
        Assert.Empty(await fixture.Store.ListTranscriptsAsync());
        Assert.Equal(0, fixture.SourceStarts);

        provider.Release.TrySetResult();
        await action.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(recorder.Snapshot.Busy);
        Assert.Equal(SessionState.Error, recorder.Snapshot.State);
        Assert.True(recorder.Snapshot.CanRetry);
        Assert.True(File.Exists(fixture.LastCapturePath));
        Assert.Empty(await fixture.Store.ListTranscriptsAsync());
        var retained = Assert.Single((await fixture.Service.ListAsync()).Items);
        Assert.Equal(selection.RecordingId, retained.Selection!.RecordingId);
        Assert.Equal(RecoveryState.Pending, retained.State);
        Assert.Equal(0, fixture.SourceStarts);

        await recorder.RetryAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
        Assert.True(recorder.Snapshot.HistorySaved);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(0, fixture.SourceStarts);
        Assert.Equal("recovered after deliberate retry",
            Assert.Single(await fixture.Store.ListTranscriptsAsync()).Text);
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        Assert.False(File.Exists(fixture.LastCapturePath));
    }

    [Fact]
    public async Task SelectedRetryReservesAdmissionAndRecoversOriginalIdentityTimeAndVocabulary()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var created = new DateTimeOffset(2025, 2, 3, 4, 5, 6, TimeSpan.Zero);
        var vocabulary = new[]
        {
            new VocabularyEntry(41, "work", "code x", "Codex"),
            new VocabularyEntry(42, "work", "ready", "prepared")
        };
        var selection = await fixture.SeedPendingAsync(created, vocabulary);
        var provider = new RecoveryProvider { Text = "code x ready", Block = true };
        await using var recorder = fixture.CreateCoordinator();

        var action = recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
            new ResolvedRecoveryProvider(fixture.Configuration, provider)));
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(recorder.Snapshot.Busy);
        Assert.True(recorder.Snapshot.Recovery!.IsReserved);
        Assert.Same(action, recorder.Completion);
        Assert.Throws<InvalidOperationException>(() => { _ = recorder.StartAsync(fixture.Request(provider)); });
        var activeSnapshot = recorder.Snapshot;
        var activeListing = await recorder.ListRecoveryAsync("invalid private cursor");
        Assert.Equal(RecoveryResultCode.UnavailableMetadata, activeListing.Code);
        Assert.Null(activeListing.Page);
        Assert.Equal(activeSnapshot, recorder.Snapshot);
        var activeSuccess = await recorder.ListRecoveryAsync();
        Assert.Equal(RecoveryResultCode.Success, activeSuccess.Code);
        Assert.Single(activeSuccess.Page!.Items);
        Assert.Equal(activeSnapshot, recorder.Snapshot);
        provider.Release.TrySetResult();
        await action.WaitAsync(TimeSpan.FromSeconds(5));

        var snapshot = recorder.Snapshot;
        Assert.Equal(selection.RecordingId, snapshot.RecordingId);
        Assert.NotEqual(selection.RecordingId, snapshot.AttemptId);
        Assert.Equal("Codex prepared", snapshot.FinalText);
        Assert.True(snapshot.HistorySaved);
        Assert.False(snapshot.Busy);
        Assert.Null(snapshot.Capture);
        Assert.True(snapshot.Recovery!.CleanupCompleted);
        Assert.Single(provider.Requests);
        Assert.Equal(new[] { "code x", "ready" }, provider.Requests[0].Vocabulary);
        var transcript = Assert.Single(await fixture.Store.ListTranscriptsAsync());
        Assert.Equal(selection.RecordingId.ToString("D"), transcript.Id);
        Assert.Equal(created, transcript.CreatedUtc);
        Assert.Equal("recovery-provider", transcript.ProviderId);
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        Assert.False(File.Exists(fixture.LastCapturePath));
        var completedFailure = await recorder.ListRecoveryAsync("invalid private cursor");
        Assert.Equal(RecoveryResultCode.UnavailableMetadata, completedFailure.Code);
        Assert.Null(completedFailure.Page);
        Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
        Assert.True(recorder.Snapshot.HistorySaved);
        var completedSuccess = await recorder.ListRecoveryAsync();
        Assert.Equal(RecoveryResultCode.Success, completedSuccess.Code);
        Assert.Empty(completedSuccess.Page!.Items);
    }

    [Fact]
    public async Task ResolverFailureReleasesSelectionAndAllowsConfigurationRepairAndNewCapture()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        await using var recorder = fixture.CreateCoordinator();

        await recorder.RecoverAsync(selection, (_, _) => throw new IOException("private resolver path"));

        Assert.False(recorder.Snapshot.Busy);
        Assert.Equal(RecoveryResultCode.ConfigurationMismatch, recorder.Snapshot.Recovery!.ResultCode);
        Assert.DoesNotContain("private", recorder.Snapshot.Message);
        Assert.Single((await fixture.Service.ListAsync()).Items);
        var start = recorder.StartAsync(fixture.Request(new RecoveryProvider()));
        Assert.False(start.IsCompleted);
        await recorder.CancelAsync();
    }

    [Fact]
    public async Task CurrentProviderMismatchAndCloudProviderAreDeniedBeforeInference()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        await using var recorder = fixture.CreateCoordinator();
        var wrong = new RecoveryProvider("wrong-provider");

        await recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
            new ResolvedRecoveryProvider(fixture.Configuration, wrong)));
        Assert.Equal(0, wrong.Calls);
        Assert.Equal(RecoveryResultCode.ConfigurationMismatch, recorder.Snapshot.Recovery!.ResultCode);

        var current = Assert.IsType<RecoverySelection>(Assert.Single((await fixture.Service.ListAsync()).Items).Selection);
        var changedConfiguration = fixture.Configuration with { Hash = new string('b', 64) };
        var changed = new RecoveryProvider();
        await recorder.RecoverAsync(current, (_, _) => Task.FromResult(
            new ResolvedRecoveryProvider(changedConfiguration, changed)));
        Assert.Equal(0, changed.Calls);
        Assert.Equal(RecoveryResultCode.ConfigurationMismatch, recorder.Snapshot.Recovery!.ResultCode);

        current = Assert.IsType<RecoverySelection>(Assert.Single((await fixture.Service.ListAsync()).Items).Selection);
        var cloud = new RecoveryProvider(destination: ProviderDestination.Cloud);
        await recorder.RecoverAsync(current, (_, _) => Task.FromResult(
            new ResolvedRecoveryProvider(fixture.Configuration, cloud)));
        Assert.Equal(0, cloud.Calls);
        Assert.Equal(RecoveryResultCode.ConfigurationMismatch, recorder.Snapshot.Recovery!.ResultCode);
    }

    [Fact]
    public async Task SelectedDiscardUsesDurableOrderingWithoutProviderOrSource()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        await using var recorder = fixture.CreateCoordinator();

        await recorder.DiscardRecoveryAsync(selection);

        Assert.Equal(0, fixture.SourceStarts);
        Assert.True(recorder.Snapshot.Recovery!.CleanupCompleted);
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        Assert.False(File.Exists(fixture.LastCapturePath));
    }

    [Fact]
    public async Task CloseDuringUncancellableResolverWaitsForSettlementThenReleasesClaimWithoutDisposingBorrowedProvider()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RecoveryProvider();
        var recorder = fixture.CreateCoordinator();
        try
        {
            var action = recorder.RecoverAsync(selection, async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                return new(fixture.Configuration, provider);
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var close = recorder.DisposeAsync().AsTask();
            Assert.False(close.IsCompleted);
            Assert.True(recorder.Snapshot.Busy);
            var competing = await new RecoveryService(new NativeStore(fixture.Paths), fixture.Paths)
                .OpenSelectedAsync(selection);
            Assert.Equal(RecoveryResultCode.Busy, competing.Code);

            release.TrySetResult();
            await Task.WhenAll(action, close).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, provider.Calls);
            Assert.Equal(0, provider.Disposals);
            var reopened = await new RecoveryService(new NativeStore(fixture.Paths), fixture.Paths)
                .OpenSelectedAsync(selection);
            Assert.Equal(RecoveryResultCode.Success, reopened.Code);
            await reopened.Session!.DisposeAsync();
        }
        finally
        {
            release.TrySetResult();
            await recorder.DisposeAsync();
        }
    }

    [Fact]
    public async Task CancelDuringSelectedReadWaitsForSettlementAndDeniesOverlappingActions()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            BeforeOpenReadAsync = _ => { entered.TrySetResult(); return release.Task; }
        };
        var provider = new RecoveryProvider();
        var recorder = fixture.CreateCoordinator();
        Task? action = null;
        Task? cancel = null;
        RecoverySession? unexpectedCompetingSession = null;
        try
        {
            action = recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
                new ResolvedRecoveryProvider(fixture.Configuration, provider)));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel = recorder.CancelAsync();

            Assert.False(cancel.IsCompleted);
            Assert.Same(action, recorder.Completion);
            Assert.True(recorder.Snapshot.Busy);
            await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.DiscardRecoveryAsync(selection));
            var competing = await new RecoveryService(new NativeStore(fixture.Paths), fixture.Paths)
                .OpenSelectedAsync(selection);
            unexpectedCompetingSession = competing.Session;
            Assert.Equal(RecoveryResultCode.Busy, competing.Code);

            release.TrySetResult();
            await Task.WhenAll(action, cancel).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, provider.Calls);
            Assert.Equal(0, provider.Disposals);
            Assert.False(recorder.Snapshot.Busy);
            Assert.Equal(RecoveryResultCode.Cancelled, recorder.Snapshot.Recovery!.ResultCode);
            var reopened = await new RecoveryService(new NativeStore(fixture.Paths), fixture.Paths)
                .OpenSelectedAsync(selection);
            Assert.Equal(RecoveryResultCode.Success, reopened.Code);
            await reopened.Session!.DisposeAsync();
        }
        finally
        {
            release.TrySetResult();
            if (unexpectedCompetingSession is not null) await unexpectedCompetingSession.DisposeAsync();
            if (action is not null) await action.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancel is not null) await cancel.WaitAsync(TimeSpan.FromSeconds(5));
            await recorder.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task CancelAtSelectedOpenBoundaryKeepsReservationUntilRealOpenObservesCancellation()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RecoveryProvider();
        var recorder = fixture.CreateCoordinator(new LiveRecorderCoordinatorRecoveryHooks(
            BeforeSelectedOpenAsync: _ => { entered.TrySetResult(); return release.Task; }));
        Task? action = null;
        Task? cancel = null;
        try
        {
            action = recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
                new ResolvedRecoveryProvider(fixture.Configuration, provider)));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel = recorder.CancelAsync();

            Assert.Same(action, recorder.Completion);
            Assert.False(cancel.IsCompleted);
            Assert.True(recorder.Snapshot.Recovery!.IsReserved);
            Assert.Equal(0, provider.Calls);

            release.TrySetResult();
            await Task.WhenAll(action, cancel).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RecoveryResultCode.Cancelled, recorder.Snapshot.Recovery!.ResultCode);
            var reopened = await new RecoveryService(new NativeStore(fixture.Paths), fixture.Paths)
                .OpenSelectedAsync(selection);
            Assert.Equal(RecoveryResultCode.Success, reopened.Code);
            await reopened.Session!.DisposeAsync();
        }
        finally
        {
            release.TrySetResult();
            if (action is not null) await action.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancel is not null) await cancel.WaitAsync(TimeSpan.FromSeconds(5));
            await recorder.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task CancelDuringUncancellableProviderWaitsThenUsesDurableDiscardWithoutDisposingProvider()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        var provider = new RecoveryProvider { Block = true, IgnoreCancellation = true };
        var recorder = fixture.CreateCoordinator();
        Task? action = null;
        Task? cancel = null;
        RecoverySession? unexpectedCompetingSession = null;
        try
        {
            action = recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
                new ResolvedRecoveryProvider(fixture.Configuration, provider)));
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel = recorder.CancelAsync();

            Assert.False(cancel.IsCompleted);
            Assert.True(recorder.Snapshot.Busy);
            await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.CleanupRecoveryAsync(selection));
            var competing = await new RecoveryService(new NativeStore(fixture.Paths), fixture.Paths)
                .OpenSelectedAsync(selection);
            unexpectedCompetingSession = competing.Session;
            Assert.Equal(RecoveryResultCode.Busy, competing.Code);

            provider.Release.TrySetResult();
            await Task.WhenAll(action, cancel).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, provider.Calls);
            Assert.Equal(0, provider.Disposals);
            Assert.False(File.Exists(fixture.LastCapturePath));
            Assert.Empty((await fixture.Service.ListAsync()).Items);
        }
        finally
        {
            provider.Release.TrySetResult();
            if (unexpectedCompetingSession is not null) await unexpectedCompetingSession.DisposeAsync();
            if (action is not null) await action.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancel is not null) await cancel.WaitAsync(TimeSpan.FromSeconds(5));
            await recorder.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task CloseDuringSelectedCleanupWaitsForSettlementBeforeReleasingClaim()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedSavedCleanupPendingAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            BeforeCleanupArtifactAsync = _ => { entered.TrySetResult(); return release.Task; }
        };
        var recorder = fixture.CreateCoordinator();
        try
        {
            var action = recorder.CleanupRecoveryAsync(selection);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var close = recorder.DisposeAsync().AsTask();

            Assert.False(close.IsCompleted);
            Assert.True(recorder.Snapshot.Busy);
            var competing = await new RecoveryService(new NativeStore(fixture.Paths), fixture.Paths)
                .OpenSelectedAsync(selection);
            Assert.Equal(RecoveryResultCode.Busy, competing.Code);

            release.TrySetResult();
            await Task.WhenAll(action, close).WaitAsync(TimeSpan.FromSeconds(5));
            var reopened = await new RecoveryService(new NativeStore(fixture.Paths), fixture.Paths)
                .OpenSelectedAsync(selection);
            Assert.NotEqual(RecoveryResultCode.Busy, reopened.Code);
            if (reopened.Session is not null) await reopened.Session.DisposeAsync();
        }
        finally
        {
            release.TrySetResult();
            await recorder.DisposeAsync();
        }
    }

    [Fact]
    public async Task AdoptedDiscardIsPublicCompletionUntilDurableCleanupAndDisposalSettle()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        var provider = new RecoveryProvider { Fail = true };
        var recorder = fixture.CreateCoordinator();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? cancel = null;
        RecoverySession? unexpectedCompetingSession = null;
        try
        {
            await recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
                new ResolvedRecoveryProvider(fixture.Configuration, provider)));
            fixture.Store.RecoveryHooks = new RecoveryStoreTestHooks
            {
                BeforeCleanupArtifactAsync = _ => { entered.TrySetResult(); return release.Task; }
            };

            cancel = recorder.CancelAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Same(cancel, recorder.Completion);
            Assert.False(cancel.IsCompleted);
            Assert.False(recorder.Completion.IsCompleted);
            Assert.True(recorder.Snapshot.Busy);
            Assert.Throws<InvalidOperationException>(() => { _ = recorder.StartAsync(fixture.Request(provider)); });
            await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.DiscardRecoveryAsync(selection));
            var competing = await new RecoveryService(new NativeStore(fixture.Paths), fixture.Paths)
                .OpenSelectedAsync(selection);
            unexpectedCompetingSession = competing.Session;
            Assert.Equal(RecoveryResultCode.Busy, competing.Code);

            release.TrySetResult();
            await cancel.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(recorder.Completion.IsCompleted);
            Assert.False(File.Exists(fixture.LastCapturePath));
            Assert.Empty((await fixture.Service.ListAsync()).Items);
            var stale = await new RecoveryService(new NativeStore(fixture.Paths), fixture.Paths)
                .OpenSelectedAsync(selection);
            Assert.NotEqual(RecoveryResultCode.Busy, stale.Code);
            if (stale.Session is not null) await stale.Session.DisposeAsync();
        }
        finally
        {
            release.TrySetResult();
            if (unexpectedCompetingSession is not null) await unexpectedCompetingSession.DisposeAsync();
            if (cancel is not null) await cancel.WaitAsync(TimeSpan.FromSeconds(5));
            await recorder.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task CachedFinalSaveFailureRetriesAtomicCommitWithoutSecondInference()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        var provider = new RecoveryProvider { Text = "code x cached" };
        fixture.Store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            BeforeHistoryCommitAsync = _ => throw new IOException("private database path")
        };
        await using var recorder = fixture.CreateCoordinator();

        await recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
            new ResolvedRecoveryProvider(fixture.Configuration, provider)));
        Assert.Equal(1, provider.Calls);
        Assert.Equal("Codex cached", recorder.Snapshot.FinalText);
        Assert.False(recorder.Snapshot.HistorySaved);
        Assert.True(recorder.Snapshot.CanRetry);
        Assert.True(File.Exists(fixture.LastCapturePath));

        fixture.Store.RecoveryHooks = new();
        await recorder.RetryAsync();
        Assert.Equal(1, provider.Calls);
        Assert.True(recorder.Snapshot.HistorySaved);
        Assert.Equal("Codex cached", Assert.Single(await fixture.Store.ListTranscriptsAsync()).Text);
        Assert.False(File.Exists(fixture.LastCapturePath));
    }

    [Fact]
    public async Task ConflictingHistoryIsNeverOverwrittenAndPendingAudioRemainsExplicitlyDiscardable()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var created = new DateTimeOffset(2025, 2, 3, 4, 5, 6, TimeSpan.Zero);
        var selection = await fixture.SeedPendingAsync(created);
        await fixture.Store.AddTranscriptAsync(new(
            selection.RecordingId.ToString("D"), "other text", created, "other-provider"));
        var provider = new RecoveryProvider { Text = "code x replacement" };
        await using var recorder = fixture.CreateCoordinator();

        await recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
            new ResolvedRecoveryProvider(fixture.Configuration, provider)));

        var existing = Assert.Single(await fixture.Store.ListTranscriptsAsync());
        Assert.Equal("other text", existing.Text);
        Assert.False(recorder.Snapshot.HistorySaved);
        Assert.True(recorder.Snapshot.CanRetry);
        Assert.True(File.Exists(fixture.LastCapturePath));
        Assert.Equal(RecoveryState.Pending, recorder.Snapshot.Recovery!.State);
        await recorder.CancelAsync();
        Assert.False(File.Exists(fixture.LastCapturePath));
    }

    [Fact]
    public async Task SavedCleanupStateRemainsCleanupOnlyAfterTranscriptRetentionAndRunsNoProvider()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedSavedCleanupPendingAsync();
        await fixture.Store.DeleteTranscriptAsync(selection.RecordingId.ToString("D"));
        var provider = new RecoveryProvider();
        await using var recorder = fixture.CreateCoordinator();

        await recorder.CleanupRecoveryAsync(selection);

        Assert.Equal(0, provider.Calls);
        Assert.Equal(0, fixture.SourceStarts);
        Assert.True(recorder.Snapshot.Recovery!.CleanupCompleted);
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        Assert.False(File.Exists(fixture.LastCapturePath));
    }

    [Fact]
    public async Task CleanupOnlyRefusesPendingAndStaleSelectionsWithoutProviderOrMutation()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        await using var recorder = fixture.CreateCoordinator();

        await recorder.CleanupRecoveryAsync(selection);
        Assert.Equal(RecoveryResultCode.Conflict, recorder.Snapshot.Recovery!.ResultCode);
        Assert.True(File.Exists(fixture.LastCapturePath));
        Assert.Single((await fixture.Service.ListAsync()).Items);

        await recorder.DiscardRecoveryAsync(selection with { Revision = Guid.NewGuid() });
        Assert.Equal(RecoveryResultCode.UnavailableMetadata, recorder.Snapshot.Recovery!.ResultCode);
        Assert.True(File.Exists(fixture.LastCapturePath));
        Assert.Single((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task CleanupSharingFailurePreservesAuthorizedRowAndLaterExplicitCleanupSucceeds()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        var provider = new RecoveryProvider { HoldAudioOpen = true };
        await using var recorder = fixture.CreateCoordinator();
        try
        {
            await recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
                new ResolvedRecoveryProvider(fixture.Configuration, provider)));
            Assert.True(recorder.Snapshot.HistorySaved);
            Assert.True(File.Exists(fixture.LastCapturePath));
            Assert.Equal(RecoveryState.SavedCleanupPending, recorder.Snapshot.Recovery!.State);

            provider.ReleaseAudio();
            await recorder.CancelAsync();
            Assert.False(File.Exists(fixture.LastCapturePath));
            Assert.Empty((await fixture.Service.ListAsync()).Items);
        }
        finally { provider.ReleaseAudio(); }
    }

    [Fact]
    public async Task InferenceFailureRetainsAdoptedOperationAndDurablePendingAuthority()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        var provider = new RecoveryProvider { Fail = true };
        await using var recorder = fixture.CreateCoordinator();

        await recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
            new ResolvedRecoveryProvider(fixture.Configuration, provider)));

        Assert.Equal(SessionState.Error, recorder.Snapshot.State);
        Assert.True(recorder.Snapshot.CanRetry);
        Assert.Equal(RecoveryResultCode.Success, recorder.Snapshot.Recovery!.ResultCode);
        Assert.Equal(RecoveryState.Pending, recorder.Snapshot.Recovery.State);
        Assert.True(File.Exists(fixture.LastCapturePath));
        Assert.False(recorder.Snapshot.Busy);
        await recorder.RetryAsync();
        Assert.Equal(2, provider.Calls);
        Assert.False(recorder.Snapshot.Busy);
        Assert.True(recorder.Snapshot.CanRetry);
        var competing = await new RecoveryService(new NativeStore(fixture.Paths), fixture.Paths)
            .OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Busy, competing.Code);
        await recorder.CancelAsync();
    }

    [Fact]
    public async Task CancelDuringSettledSuccessfulAtomicSaveKeepsKnownHistoryAndCleansOnlyAfterCommitSettles()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            AfterHistoryCommitAsync = async () => { committed.TrySetResult(); await release.Task; }
        };
        var provider = new RecoveryProvider { Text = "code x committed" };
        await using var recorder = fixture.CreateCoordinator();
        try
        {
            var recovery = recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
                new ResolvedRecoveryProvider(fixture.Configuration, provider)));
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var cancel = recorder.CancelAsync();
            Assert.False(cancel.IsCompleted);
            Assert.True(File.Exists(fixture.LastCapturePath));
            release.TrySetResult();
            await Task.WhenAll(recovery, cancel).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(recorder.Snapshot.HistorySaved);
            Assert.Equal("Codex committed", Assert.Single(await fixture.Store.ListTranscriptsAsync()).Text);
            Assert.False(File.Exists(fixture.LastCapturePath));
            Assert.Empty((await fixture.Service.ListAsync()).Items);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task LostSuccessfulAtomicSaveAcknowledgementReconcilesWithoutDuplicateHistoryOrInference()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        fixture.Store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            AfterHistoryCommit = () => throw new IOException("lost acknowledgement")
        };
        var provider = new RecoveryProvider { Text = "code x reconciled" };
        await using var recorder = fixture.CreateCoordinator();

        await recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
            new ResolvedRecoveryProvider(fixture.Configuration, provider)));

        Assert.Equal(1, provider.Calls);
        Assert.True(recorder.Snapshot.HistorySaved);
        Assert.True(recorder.Snapshot.Recovery!.CleanupCompleted);
        Assert.Equal("Codex reconciled", Assert.Single(await fixture.Store.ListTranscriptsAsync()).Text);
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        Assert.False(File.Exists(fixture.LastCapturePath));
    }

    [Fact]
    public async Task CancelAfterDeferredCommitReconciliationPreservesKnownHistoryThroughCleanupAndClose()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        var selection = await fixture.SeedPendingAsync();
        fixture.Store.RecoveryHooks = new RecoveryStoreTestHooks
        {
            AfterHistoryCommit = () => throw new IOException("lost acknowledgement"),
            BeforeReconcileAsync = _ => throw new IOException("temporary reconciliation failure")
        };
        var provider = new RecoveryProvider { Text = "code x deferred" };
        var recorder = fixture.CreateCoordinator();
        try
        {
            await recorder.RecoverAsync(selection, (_, _) => Task.FromResult(
                new ResolvedRecoveryProvider(fixture.Configuration, provider)));
            Assert.Equal(1, provider.Calls);
            Assert.False(recorder.Snapshot.HistorySaved);
            Assert.True(recorder.Snapshot.CanRetry);
            Assert.Single(await fixture.Store.ListTranscriptsAsync());
            Assert.True(File.Exists(fixture.LastCapturePath));

            fixture.Store.RecoveryHooks = new();
            var cancel = recorder.CancelAsync();
            Assert.Same(cancel, recorder.Completion);
            await cancel.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, provider.Calls);
            Assert.True(recorder.Snapshot.HistorySaved);
            Assert.Equal("Codex deferred", Assert.Single(await fixture.Store.ListTranscriptsAsync()).Text);
            Assert.False(File.Exists(fixture.LastCapturePath));
            Assert.Empty((await fixture.Service.ListAsync()).Items);
            await recorder.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(recorder.Snapshot.HistorySaved);
        }
        finally { await recorder.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task ListingMetadataFailureIsSanitizedAndDoesNotReserveOrLaunchWork()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        await using var recorder = fixture.CreateCoordinator();

        var snapshot = recorder.Snapshot;
        var failure = await recorder.ListRecoveryAsync("invalid private cursor");

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, failure.Code);
        Assert.Null(failure.Page);
        Assert.Equal("Recovery metadata is unavailable.", failure.Message);
        Assert.Equal(snapshot, recorder.Snapshot);
        Assert.False(recorder.Snapshot.Busy);
        Assert.Equal(0, fixture.SourceStarts);
        Assert.DoesNotContain("cursor", failure.Message, StringComparison.OrdinalIgnoreCase);

        var success = await recorder.ListRecoveryAsync();
        Assert.Equal(RecoveryResultCode.Success, success.Code);
        Assert.Empty(success.Page!.Items);
        Assert.Equal(snapshot, recorder.Snapshot);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var simultaneous = await Task.WhenAll(
            recorder.ListRecoveryAsync(),
            recorder.ListRecoveryAsync("another invalid cursor"),
            recorder.ListRecoveryAsync(cancellationToken: cancelled.Token));
        Assert.Equal(RecoveryResultCode.Success, simultaneous[0].Code);
        Assert.NotNull(simultaneous[0].Page);
        Assert.Equal(RecoveryResultCode.UnavailableMetadata, simultaneous[1].Code);
        Assert.Null(simultaneous[1].Page);
        Assert.Equal(RecoveryResultCode.Cancelled, simultaneous[2].Code);
        Assert.Null(simultaneous[2].Page);
        Assert.Equal(snapshot, recorder.Snapshot);
    }

    [Fact]
    public async Task ListingOutcomeRemainsPerCallAfterCompletedCaptureFreeOrdinaryWork()
    {
        await using var fixture = await CoordinatorRecoveryFixture.CreateAsync();
        await fixture.SeedPendingAsync();
        var saved = 0;
        var provider = new RecoveryProvider { Text = "ordinary final" };
        var recorder = new LiveRecorderCoordinator(
            fixture.Paths.Sessions,
            () => new CoordinatorRecoveryFixture.OneShotSource(),
            (_, _) => { saved++; return Task.CompletedTask; },
            fixture.Service);
        try
        {
            await recorder.StartAsync(fixture.Request(provider));
            await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, saved);
            Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
            Assert.Null(recorder.Snapshot.Capture);
            var ownerSnapshot = recorder.Snapshot;

            var failure = await recorder.ListRecoveryAsync("invalid private cursor");
            Assert.Equal(RecoveryResultCode.UnavailableMetadata, failure.Code);
            Assert.Null(failure.Page);
            Assert.Equal(ownerSnapshot, recorder.Snapshot);

            var success = await recorder.ListRecoveryAsync();
            Assert.Equal(RecoveryResultCode.Success, success.Code);
            Assert.Single(success.Page!.Items);
            Assert.Equal(ownerSnapshot, recorder.Snapshot);
        }
        finally { await recorder.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task MissingOptionalRecoveryServiceReturnsTruthfulRefusalWithoutStartingAnything()
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskNoRecovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var sourceStarts = 0;
        await using var recorder = new LiveRecorderCoordinator(
            root,
            () => { sourceStarts++; return new CoordinatorRecoveryFixture.NeverStartedSource(); },
            (_, _) => Task.CompletedTask);
        try
        {
            var listing = await recorder.ListRecoveryAsync();
            Assert.Equal(RecoveryResultCode.UnavailableMetadata, listing.Code);
            Assert.Null(listing.Page);
            Assert.Equal("Recovery storage is not available.", listing.Message);

            await recorder.DiscardRecoveryAsync(new(Guid.NewGuid(), Guid.NewGuid(), RecoveryState.Pending));
            Assert.Equal(RecoveryResultCode.UnavailableMetadata, recorder.Snapshot.Recovery!.ResultCode);
            Assert.False(recorder.Snapshot.Busy);
            Assert.Equal(0, sourceStarts);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}

internal sealed class CoordinatorRecoveryFixture : IAsyncDisposable
{
    private CoordinatorRecoveryFixture(string root, AppPaths paths, NativeStore store, RecorderConfiguration configuration)
    {
        Root = root;
        Paths = paths;
        Store = store;
        Service = new RecoveryService(store, paths);
        Configuration = configuration;
    }

    internal string Root { get; }
    internal AppPaths Paths { get; }
    internal NativeStore Store { get; }
    internal RecoveryService Service { get; }
    internal RecorderConfiguration Configuration { get; }
    internal string LastCapturePath { get; private set; } = "";
    internal int SourceStarts { get; private set; }

    internal static async Task<CoordinatorRecoveryFixture> CreateAsync(bool nativeGpu = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "WhisperDeskCoordinatorRecovery", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        var runtime = Path.Combine(root, "runtime.exe");
        var model = Path.Combine(root, "model.bin");
        await File.WriteAllBytesAsync(runtime, [1]);
        await File.WriteAllBytesAsync(model, [2]);
        var configuration = nativeGpu
            ? new RecorderConfiguration("NemoNative", "", model, new string('a', 64), runtime, root, 1, 0)
            : new RecorderConfiguration("WhisperCpp", runtime, model, new string('a', 64), ExpectedBytes: 0, RequestedDevice: -1);
        return new(root, paths, store, configuration);
    }

    internal RecorderRequest Request(ITranscriptionProvider provider, IReadOnlyList<VocabularyEntry>? vocabulary = null) =>
        new(Configuration, "selected-mic", "work", vocabulary ?? [], provider);

    internal async Task<RecoverySelection> SeedPendingAsync(
        DateTimeOffset? createdUtc = null,
        IReadOnlyList<VocabularyEntry>? vocabulary = null)
    {
        var id = Guid.NewGuid();
        var spool = await CaptureSpool.CreateAsync(id, Paths.Sessions);
        CaptureResult capture;
        try
        {
            spool.Append(id, new byte[] { 1, 0, 2, 0, 3, 0, 4, 0 });
            capture = await spool.StopAsync();
        }
        finally { await spool.DisposeAsync(); }
        LastCapturePath = capture.Artifact.Path;
        var provider = new RecoveryProvider();
        await using var session = Service.CreateLiveOwner(
            id,
            createdUtc ?? new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero),
            Request(provider, vocabulary ?? [new VocabularyEntry(41, "work", "code x", "Codex")]),
            capture);
        var result = await session.RegisterCompleteAsync();
        Assert.Equal(RecoveryResultCode.Success, result.Code);
        return session.Descriptor!.Selection;
    }

    internal async Task<RecoverySelection> SeedSavedCleanupPendingAsync()
    {
        var id = Guid.NewGuid();
        var spool = await CaptureSpool.CreateAsync(id, Paths.Sessions);
        CaptureResult capture;
        try
        {
            spool.Append(id, new byte[] { 1, 0, 2, 0, 3, 0, 4, 0 });
            capture = await spool.StopAsync();
        }
        finally { await spool.DisposeAsync(); }
        LastCapturePath = capture.Artifact.Path;
        var provider = new RecoveryProvider();
        await using var session = Service.CreateLiveOwner(
            id,
            new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero),
            Request(provider, [new VocabularyEntry(41, "work", "code x", "Codex")]),
            capture);
        Assert.Equal(RecoveryResultCode.Success, (await session.RegisterCompleteAsync()).Code);
        Assert.Equal(RecoveryResultCode.Success, (await session.OpenReadAsync()).Code);
        var committed = await session.CommitTranscriptAsync("saved text");
        Assert.True(committed.HistoryCommitted);
        return session.Descriptor!.Selection;
    }

    internal LiveRecorderCoordinator CreateCoordinator() => new(
        Paths.Sessions,
        () =>
        {
            SourceStarts++;
            return new NeverStartedSource();
        },
        (_, _) => throw new InvalidOperationException("Recovery must replace ordinary save."),
        Service);

    internal LiveRecorderCoordinator CreateCoordinator(LiveRecorderCoordinatorRecoveryHooks recoveryHooks) => new(
        Paths.Sessions,
        () =>
        {
            SourceStarts++;
            return new NeverStartedSource();
        },
        (_, _) => throw new InvalidOperationException("Recovery must replace ordinary save."),
        (id, token) => CaptureSpool.CreateAsync(id, Paths.Sessions, cancellationToken: token),
        null,
        Service,
        recoveryHooks);

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(Root, true); } catch { }
        return ValueTask.CompletedTask;
    }

    internal sealed class NeverStartedSource : IRecorderSource
    {
        public Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal sealed class OneShotSource : IRecorderSource
    {
        public Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault, CancellationToken cancellationToken)
        {
            samples([0.25f, -0.25f, 0.125f, -0.125f]);
            return Task.CompletedTask;
        }

        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class RecoveryProvider : ITranscriptionProvider, IAsyncDisposable
{
    private readonly string _id;
    private readonly ProviderDestination _destination;
    internal RecoveryProvider(string id = "recovery-provider", ProviderDestination destination = ProviderDestination.Local)
    {
        _id = id;
        _destination = destination;
    }

    internal string Text { get; set; } = "recovered";
    internal bool Block { get; set; }
    internal bool IgnoreCancellation { get; set; }
    internal int Calls { get; private set; }
    internal int Disposals { get; private set; }
    internal List<TranscriptionRequest> Requests { get; } = [];
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FileStream? _heldAudio;
    internal bool HoldAudioOpen { get; set; }
    internal bool Fail { get; set; }
    public ProviderCapabilities Capabilities => new(_id, _id, _destination, false, true, new HashSet<string> { "en" });

    public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken)
    {
        Calls++;
        Requests.Add(request);
        if (HoldAudioOpen)
            _heldAudio = File.Open(request.AudioPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Entered.TrySetResult();
        if (Block)
        {
            if (IgnoreCancellation) await Release.Task;
            else await Release.Task.WaitAsync(cancellationToken);
        }
        if (Fail) throw new IOException("private provider path");
        return new(request.SessionId, Text, _id, 0);
    }

    public ValueTask DisposeAsync()
    {
        Disposals++;
        return ValueTask.CompletedTask;
    }


    internal void ReleaseAudio()
    {
        _heldAudio?.Dispose();
        _heldAudio = null;
    }
}
